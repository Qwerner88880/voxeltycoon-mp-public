using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Cities;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Контракт «Поставщик → Заказчик» на один ресурс. Пока контракт действует, другие
/// компании не могут поставлять этот ресурс этому Заказчику.</summary>
public sealed class ContractRecord
{
	public int Id;

	public int ItemId;

	public string CustomerGuid;

	public string SupplierGuid;

	/// <summary>Игровые дни (WorldTime × GameDaysPerSecond).</summary>
	public double SignedAt;

	public double ExpiresAt;

	public float Satisfaction;

	public double LastDeliveryAt;

	public double LastEvalAt;

	public bool Active;

	public string EndReason;

	public double EndedAt;

	public int Delivered;

	/// <summary>Ключ причины последнего изменения удовлетворённости (показывается в карточке).</summary>
	public string LastReason;

	/// <summary>Дни последних визитов с поставкой (до 8): по ним считается обычный ритм.</summary>
	public List<double> VisitDays = new();

	/// <summary>Сбой графика по текущей паузе уже учтён (сбрасывается следующей поставкой).</summary>
	public bool ScheduleFailed;
}

/// <summary>Реестр контрактов (хост — источник истины; клиенты получают снимок через
/// ContractSync). Названия сторон: Заказчик — компания, которой продают; Поставщик — та,
/// что поставляет по контракту.</summary>
public static class ContractRegistry
{
	public const double DurationDays = 60.0;

	public const float StartSatisfaction = 50f;

	public const float RenewMinSatisfaction = 60f;

	/// <summary>Неустойка до инфляции (внутренние доллары игры).</summary>
	public const double PenaltyBase = 500000.0;

	/// <summary>Окно «права первого» после первой поставки Заказчику, игровые дни.</summary>
	public const double FirstRightDays = 7.0;

	/// <summary>Карантин для Поставщика у Заказчика после срыва по удовлетворённости.</summary>
	public const double BanDays = 30.0;

	private const double GraceDays = 3.0;

	private const float GapLossPerDay = 4f;

	private const double LongTransitDays = 20.0;

	private const float DailyGainCap = 12f;

	private const double VisitGapDays = 0.2;

	private const int VisitCacheCap = 4096;

	private const double VisitStaleDays = 2.0;

	private const float ScheduleFailPenalty = 3f;

	private const float StockPenaltyPerDay = 2f;

	private const float StockLow = 0.10f;

	private const float StockHigh = 0.95f;

	// «машина → (день последней разгрузки, заполненность в начале визита)»
	private static readonly Dictionary<int, (double LastAt, float Fill)> _unitVisit = new();

	// «контракт|визит источника → день первого cargo визита»: один визит даёт один прирост
	// удовлетворённости независимо от числа принятых cargo (машина/склад/станция).
	private static readonly Dictionary<string, double> _deliveryVisitAt = new();

	private static readonly object Gate = new();

	private static List<ContractRecord> _all = new();

	private static int _nextId = 1;

	// «Заказчик|ресурс» -> поставщик -> игровой день последней поставки
	private static Dictionary<string, Dictionary<string, double>> _deliverers = new();

	// «Заказчик|ресурс» -> (первый поставщик, право действует до дня)
	private static Dictionary<string, FirstRight> _firstRight = new();

	// за какой игровой день и сколько уже начислено удовлетворённости по контракту
	private static readonly Dictionary<int, (long Day, float Gained)> _dayGain = new();

	// «Поставщик|Заказчик» -> игровой день, до которого подписать контракт нельзя (срыв по
	// удовлетворённости: 30 дней карантина именно для этой пары, другие компании не ограничены)
	private static Dictionary<string, double> _banUntil = new();

	// «cityId|itemId» -> компания, которая первой поставила ресурс в это предприятие.
	// Городской спрос в ванили общий; для витрины «кто занял предприятие» храним
	// только факт первой успешной продажи, не меняя правил поставок.
	private static Dictionary<string, string> _cityClaims = new();

	private static bool _dirty;

	private static double _lastTickDay = -1.0;

	public sealed class FirstRight
	{
		public string SupplierGuid;

		public double Until;
	}

	public static bool Active => CompanyRegistry.IsSeparate;

	public static bool TakeDirty()
	{
		bool dirty = _dirty;
		_dirty = false;
		return dirty;
	}

	/// <summary>Только для тестов: подмена игрового времени и уровня склада Заказчика.</summary>
	internal static Func<double> NowProvider;

	internal static Func<string, int, float?> StockProvider;

	internal static void ResetForTest()
	{
		lock (Gate)
		{
			ResetCoreState();
			NowProvider = null;
			StockProvider = null;
		}
	}

	private static void ResetCoreState()
	{
		_all = new List<ContractRecord>();
		_nextId = 1;
		_deliverers = new Dictionary<string, Dictionary<string, double>>();
		_firstRight = new Dictionary<string, FirstRight>();
		_banUntil = new Dictionary<string, double>();
		_cityClaims = new Dictionary<string, string>();
		_dayGain.Clear();
		_unitVisit.Clear();
		_deliveryVisitAt.Clear();
		_dirty = false;
		_lastTickDay = -1.0;
	}

	internal static void SeedForTest(ContractRecord contract)
	{
		lock (Gate)
		{
			_all.Add(contract);
		}
	}

	public static double NowDays()
	{
		if (NowProvider != null)
		{
			return NowProvider();
		}
		var time = LazyManager<TimeManager>.Current;
		return time == null ? 0.0 : time.WorldTimeAsDouble * TimeManager.GameDaysPerSecond;
	}

	// Время экономической операции: в реплее — записанное в заголовке журнала (а не
	// откатанное время сейва), в живой операции — текущее игровое время, которое тут же
	// уходит в заголовок для будущего краш-реплея. Хост-локальные вызовы вне операции
	// (CurrentOpSeq == 0) ничего не записывают.
	private static double OperationNow()
	{
		if (ModEntry.ReplayingJournal)
		{
			return MpOpContext.JournalOpTimeDaysOrNull ?? NowDays();
		}
		if (MpOpContext.CurrentOpSeq != 0 && MpOpContext.JournalOpTimeDaysOrNull is double journaled)
		{
			return journaled;
		}
		double now = NowDays();
		if (MpOpContext.CurrentOpSeq != 0)
		{
			MpOpContext.NoteJournalOpTime(now);
		}
		return now;
	}

	private static string PairKey(string customerGuid, int itemId)
	{
		return $"{customerGuid}|{itemId}";
	}

	public static List<ContractRecord> Snapshot()
	{
		lock (Gate)
		{
			return new List<ContractRecord>(_all);
		}
	}

	public static ContractRecord ActiveFor(string customerGuid, int itemId)
	{
		lock (Gate)
		{
			foreach (var contract in _all)
			{
				if (contract.Active && contract.ItemId == itemId && contract.CustomerGuid == customerGuid)
				{
					return contract;
				}
			}
			return null;
		}
	}

	private static string CityClaimKey(int cityId, int itemId)
	{
		return cityId + "|" + itemId;
	}

	public static string CityClaimCompany(int cityId, int itemId)
	{
		lock (Gate)
		{
			_cityClaims.TryGetValue(CityClaimKey(cityId, itemId), out string companyGuid);
			return companyGuid;
		}
	}

	public static void RecordCitySupply(CityDemand demand, Company supplier)
	{
		if (!Active || demand == null || demand.City == null || supplier == null)
		{
			return;
		}
		var net = ModEntry.Net;
		if (net != null && net.IsActive && !net.IsHost)
		{
			return;
		}
		string companyGuid = DepositRules.GuidOf(supplier);
		if (string.IsNullOrEmpty(companyGuid))
		{
			return;
		}
		string key = CityClaimKey(demand.City.Id, demand.Item.AssetId);
		lock (Gate)
		{
			if (_cityClaims.ContainsKey(key))
			{
				return;
			}
			_cityClaims[key] = companyGuid;
			_dirty = true;
		}
	}

	/// <summary>Поставщику запрещена поставка: у Заказчика на этот ресурс есть контракт с другим.</summary>
	public static bool IsBlocked(string customerGuid, int itemId, string supplierGuid)
	{
		if (string.IsNullOrEmpty(customerGuid) || string.IsNullOrEmpty(supplierGuid) || customerGuid == supplierGuid)
		{
			return false;
		}
		var contract = ActiveFor(customerGuid, itemId);
		return contract != null && contract.SupplierGuid != supplierGuid;
	}

	/// <summary>Смена состава компаний (слияние в «вместе», разделение, загрузка мира):
	/// контракты, пары «Заказчик|ресурс» и городские claim'ы, у которых не стало компании,
	/// аннулируются — без неустойки, договор нарушил не игрок. Слияние убирает
	/// компании-доноры, а вернувшимся после разделения игрокам выдаются новые компании
	/// с новыми идентификаторами: старый контракт ссылался на отсутствующую компанию,
	/// поставки по нему не засчитывались, и он гарантированно заканчивался неустойкой
	/// в никуда, а «Доступно к подписи» предлагал несуществующего Заказчика.
	/// Возвращает число аннулированных контрактов</summary>
	public static int AnnulForVanishedCompanies()
	{
		// известные компании снимаются заранее: реестр компаний не берётся под локом контрактов
		var known = new HashSet<string>();
		foreach (var company in CompanyRegistry.Companies)
		{
			known.Add(company.Guid);
		}
		var vanished = new List<ContractRecord>();
		lock (Gate)
		{
			foreach (var contract in _all)
			{
				if (contract.Active && (!known.Contains(contract.CustomerGuid) || !known.Contains(contract.SupplierGuid)))
				{
					vanished.Add(contract);
				}
			}
			RemoveVanishedPairs(known);
		}
		for (int i = 0; i < vanished.Count; i++)
		{
			MpLog.Info($"CONTRACT {vanished[i].Id} annulled: a company of the contract is gone");
			End(vanished[i], "annulled", payerGuid: null, receiverGuid: null);
		}
		return vanished.Count;
	}

	// Под локом реестра: пары и карантин, чья компания исчезла, — иначе «Доступно
	// к подписи» предлагает несуществующего Заказчика
	private static void RemoveVanishedPairs(HashSet<string> known)
	{
		var deliverers = new Dictionary<string, Dictionary<string, double>>();
		foreach (var pair in _deliverers)
		{
			if (FirstCompanyKnown(pair.Key, known))
			{
				var suppliers = new Dictionary<string, double>();
				foreach (var supplier in pair.Value)
				{
					if (known.Contains(supplier.Key))
					{
						suppliers[supplier.Key] = supplier.Value;
					}
				}
				if (suppliers.Count > 0)
				{
					deliverers[pair.Key] = suppliers;
				}
			}
		}
		_deliverers = deliverers;
		var rights = new Dictionary<string, FirstRight>();
		foreach (var pair in _firstRight)
		{
			if (FirstCompanyKnown(pair.Key, known) && known.Contains(pair.Value.SupplierGuid))
			{
				rights[pair.Key] = pair.Value;
			}
		}
		_firstRight = rights;
		var bans = new Dictionary<string, double>();
		foreach (var ban in _banUntil)
		{
			if (FirstCompanyKnown(ban.Key, known) && known.Contains(ban.Key.Substring(ban.Key.IndexOf('|') + 1)))
			{
				bans[ban.Key] = ban.Value;
			}
		}
		_banUntil = bans;
		// Городские claim'ы тоже привязаны к компании: после merge→coop→separate
		// предприятия исчезнувших компаний навсегда показывались как «Взято · компания
		// неизвестна», а RecordCitySupply не перезаписывал занятую запись. Живые
		// claim'ы не трогаем; если что-то отфильтровали — нужна рассылка нового снимка.
		var claims = new Dictionary<string, string>();
		foreach (var claim in _cityClaims)
		{
			if (known.Contains(claim.Value))
			{
				claims[claim.Key] = claim.Value;
			}
		}
		if (claims.Count != _cityClaims.Count)
		{
			_cityClaims = claims;
			_dirty = true;
		}
	}

	// ключ «Компания|ресурс» или «Поставщик|Заказчик»: первая часть — идентификатор компании
	private static bool FirstCompanyKnown(string pairKey, HashSet<string> known)
	{
		int bar = pairKey.IndexOf('|');
		return bar > 0 && known.Contains(pairKey.Substring(0, bar));
	}

	/// <summary>Пары (Заказчик, ресурс), по которым компания может подписать контракт сейчас.</summary>
	public static List<(string CustomerGuid, int ItemId)> SignableFor(string supplierGuid)
	{
		var result = new List<(string, int)>();
		lock (Gate)
		{
			foreach (var pair in _deliverers)
			{
				if (!pair.Value.ContainsKey(supplierGuid))
				{
					continue;
				}
				// ключ мог приехать из сети/сейва (LoadFromJson) без валидации формата —
				// повреждённый пропускаем, а не роняем вкладку контрактов
				int bar = pair.Key.IndexOf('|');
				if (bar <= 0 || !int.TryParse(pair.Key.Substring(bar + 1), out int itemId))
				{
					continue;
				}
				string customerGuid = pair.Key.Substring(0, bar);
				if (CanSignUnlocked(supplierGuid, customerGuid, itemId, out _))
				{
					result.Add((customerGuid, itemId));
				}
			}
		}
		return result;
	}

	private static bool CanSignUnlocked(string supplierGuid, string customerGuid, int itemId, out string reason)
	{
		reason = null;
		bool replay = ModEntry.ReplayingJournal;
		if (supplierGuid == customerGuid)
		{
			reason = "contract_not_party";
			return false;
		}
		if (CompanyRegistry.ByGuid(customerGuid) == null)
		{
			// компании-Заказчика в мире нет: такой контракт заранее обречён на неустойку
			reason = "contract_not_deliverer";
			return false;
		}
		foreach (var contract in _all)
		{
			if (contract.Active && contract.ItemId == itemId && contract.CustomerGuid == customerGuid)
			{
				reason = "contract_exists";
				return false;
			}
		}
		if (replay)
		{
			// В реплее подпись уже подтверждена хостом: поставка/карантин/право первого
			// могли измениться после сейва и не восстановлены журналом.
			return true;
		}
		if (_banUntil.TryGetValue($"{supplierGuid}|{customerGuid}", out double banUntil)
			&& banUntil > (MpOpContext.JournalOpTimeDaysOrNull ?? NowDays()))
		{
			reason = "contract_banned";
			return false;
		}
		if (!(_deliverers.TryGetValue(PairKey(customerGuid, itemId), out var bySupplier) && bySupplier.ContainsKey(supplierGuid)))
		{
			reason = "contract_not_deliverer";
			return false;
		}
		if (_firstRight.TryGetValue(PairKey(customerGuid, itemId), out var right)
			&& right.Until > (MpOpContext.JournalOpTimeDaysOrNull ?? NowDays())
			&& right.SupplierGuid != supplierGuid)
		{
			reason = "contract_first_right";
			return false;
		}
		return true;
	}

	public struct DeliveryVisit
	{
		public float Fill;

		public string Key;
	}

	/// <summary>Хост: поставка ресурса Заказчику (разгрузка прошла, не предпросмотр).</summary>
	public static void OnDelivery(string supplierGuid, string customerGuid, int itemId, double transitDays, float fill = 1f)
	{
		OnDeliveryVisit(supplierGuid, customerGuid, itemId, transitDays, new DeliveryVisit { Fill = fill });
	}

	/// <summary>То же с ключом визита источника: один визит даёт один прирост независимо от числа cargo.</summary>
	public static void OnDeliveryVisit(string supplierGuid, string customerGuid, int itemId, double transitDays, DeliveryVisit visit)
	{
		if (string.IsNullOrEmpty(supplierGuid) || string.IsNullOrEmpty(customerGuid) || supplierGuid == customerGuid)
		{
			return;
		}
		double now = NowDays();
		lock (Gate)
		{
			string key = PairKey(customerGuid, itemId);
			if (!_deliverers.TryGetValue(key, out var bySupplier))
			{
				bySupplier = new Dictionary<string, double>();
				_deliverers[key] = bySupplier;
			}
			bool first = bySupplier.Count == 0;
			bySupplier[supplierGuid] = now;
			if (first || !_firstRight.ContainsKey(key))
			{
				_firstRight[key] = new FirstRight { SupplierGuid = supplierGuid, Until = now + FirstRightDays };
			}
			var contract = ActiveFor(customerGuid, itemId);
			if (contract != null && contract.SupplierGuid == supplierGuid
				&& (string.IsNullOrEmpty(visit.Key) || TryBeginDeliveryVisit(contract, now, visit.Key)))
			{
				ApplyDeliveryGain(contract, now, transitDays, visit.Fill);
			}
			_dirty = true;
		}
	}

	private static bool TryBeginDeliveryVisit(ContractRecord contract, double now, string visitKey)
	{
		string visitRecordKey = contract.Id.ToString() + "|" + visitKey;
		if (_deliveryVisitAt.TryGetValue(visitRecordKey, out double visitFirstAt) && now - visitFirstAt <= VisitGapDays)
		{
			return false;
		}
		_deliveryVisitAt[visitRecordKey] = now;
		if (_deliveryVisitAt.Count > VisitCacheCap)
		{
			TrimDeliveryVisits(now);
		}
		return true;
	}

	private static void ApplyDeliveryGain(ContractRecord contract, double now, double transitDays, float fill)
	{
		// новый визит: между поставками прошло больше VisitGapDays
		if (contract.LastDeliveryAt <= 0.0 || now - contract.LastDeliveryAt > VisitGapDays)
		{
			contract.VisitDays.Add(now);
			while (contract.VisitDays.Count > 8)
			{
				contract.VisitDays.RemoveAt(0);
			}
		}
		contract.ScheduleFailed = false;
		float delta;
		string reason = "delivery_ok";
		if (transitDays > LongTransitDays)
		{
			delta = -0.3f;
			reason = "slow";
		}
		else
		{
			delta = transitDays <= 5.0 ? 0.6f : 0.5f;
			if (contract.LastDeliveryAt > 0.0 && now - contract.LastDeliveryAt <= 6.0)
			{
				delta += 0.2f;
			}
			// мягко: неполная машина даёт меньший прирост, ничего не отнимает
			delta *= ContractMath.FillFactor(fill);
			if (fill < ContractMath.HalfFill)
			{
				reason = "empty_trucks";
			}
		}
		contract.LastReason = reason;
		long day = (long)now;
		_dayGain.TryGetValue(contract.Id, out var gain);
		if (gain.Day != day)
		{
			gain = (day, 0f);
		}
		if (delta > 0f)
		{
			delta = Math.Min(delta, Math.Max(0f, DailyGainCap - gain.Gained));
			gain.Gained += delta;
		}
		_dayGain[contract.Id] = gain;
		contract.Satisfaction = Math.Max(0f, Math.Min(100f, contract.Satisfaction + delta));
		contract.LastDeliveryAt = now;
		contract.Delivered++;
	}

	public static bool TrySign(string supplierGuid, string customerGuid, int itemId, out string reason)
	{
		lock (Gate)
		{
			bool replay = ModEntry.ReplayingJournal;
			double? replayNow = replay ? MpOpContext.JournalOpTimeDaysOrNull : null;
			if (replayNow.HasValue)
			{
				// TickHost в реплее не идёт: контракт, истёкший после сейва до подписи,
				// снимаем по записанному времени операции, иначе contract_exists отвергнет
				// уже подтверждённую подпись.
				ExpireOverdueReplayContracts(customerGuid, itemId, replayNow.Value);
			}
			if (!CanSignUnlocked(supplierGuid, customerGuid, itemId, out reason))
			{
				return false;
			}
			if (_nextId <= 0 || _nextId == int.MaxValue)
			{
				reason = "apply_error";
				return false;
			}
			double now = replay ? (replayNow ?? NowDays()) : OperationNow();
			_all.Add(new ContractRecord
			{
				Id = _nextId++,
				ItemId = itemId,
				CustomerGuid = customerGuid,
				SupplierGuid = supplierGuid,
				SignedAt = now,
				ExpiresAt = now + DurationDays,
				Satisfaction = StartSatisfaction,
				LastDeliveryAt = now,
				LastEvalAt = now,
				Active = true
			});
			_dirty = true;
			return true;
		}
	}

	private static void ExpireOverdueReplayContracts(string customerGuid, int itemId, double now)
	{
		for (int i = 0; i < _all.Count; i++)
		{
			var contract = _all[i];
			if (contract.Active && contract.ItemId == itemId && contract.CustomerGuid == customerGuid
				&& contract.ExpiresAt <= now)
			{
				End(contract, "expired", payerGuid: null, receiverGuid: null, operationTimeDays: now);
			}
		}
	}

	public static bool TryRenew(int contractId, string byGuid, out string reason)
	{
		lock (Gate)
		{
			reason = null;
			bool replay = ModEntry.ReplayingJournal;
			var contract = _all.Find(c => c.Id == contractId && c.Active);
			if (contract == null)
			{
				reason = "contract_not_found";
				return false;
			}
			if (contract.SupplierGuid != byGuid)
			{
				reason = "contract_not_party";
				return false;
			}
			if (!replay && contract.Satisfaction < RenewMinSatisfaction)
			{
				reason = "contract_satisfaction_low";
				return false;
			}
			double now = OperationNow();
			contract.ExpiresAt = now + DurationDays;
			_dirty = true;
			return true;
		}
	}

	/// <summary>Расторжение стороной контракта: неустойку платит инициатор другой стороне.</summary>
	public static bool TryTerminate(int contractId, string byGuid, out string reason)
	{
		ContractRecord contract;
		lock (Gate)
		{
			reason = null;
			contract = _all.Find(c => c.Id == contractId && c.Active);
			if (contract == null)
			{
				reason = "contract_not_found";
				return false;
			}
			if (contract.SupplierGuid != byGuid && contract.CustomerGuid != byGuid)
			{
				reason = "contract_not_party";
				return false;
			}
		}
		string receiver = contract.SupplierGuid == byGuid ? contract.CustomerGuid : contract.SupplierGuid;
		End(contract, "manual", payerGuid: byGuid, receiverGuid: receiver, operationTimeDays: OperationNow());
		return true;
	}

	private static void End(ContractRecord contract, string endReason, string payerGuid, string receiverGuid,
		double? operationTimeDays = null)
	{
		lock (Gate)
		{
			if (!contract.Active)
			{
				return;
			}
			contract.Active = false;
			contract.EndReason = endReason;
			contract.EndedAt = operationTimeDays ?? NowDays();
			// суточный кап прироста закончившемуся контракту больше не читается (OnDelivery
			// заходит только в активные) — без удаления записи копятся на каждый когда-либо
			// подписанный контракт до ближайшего Clear/LoadFromJson
			_dayGain.Remove(contract.Id);
			if (endReason == "unsatisfied")
			{
				_banUntil[$"{contract.SupplierGuid}|{contract.CustomerGuid}"] = contract.EndedAt + BanDays;
			}
			_dirty = true;
		}
		if (string.IsNullOrEmpty(payerGuid))
		{
			return;
		}
		try
		{
			double penalty = ResolvePenalty();
			var payer = CompanyRegistry.GameCompany(CompanyRegistry.ByGuid(payerGuid));
			var receiver = CompanyRegistry.GameCompany(CompanyRegistry.ByGuid(receiverGuid));
			// H-3: без плательщика получатель не должен получать штраф из воздуха.
			// Если получатель не найден — плательщик всё равно исполняет обязательство.
			if (payer == null)
			{
				MpLog.Error($"CONTRACT {contract.Id} ended ({endReason}): payer not found — penalty {penalty:F0} not transferred");
				return;
			}
			// списание «в минус»: долг компании-плательщика, получатель получает полную сумму
			MutationJournal.NoteUncovered("contract end penalty; not invertible");
			payer.AddMoney(0.0 - penalty, 0, false);
			receiver?.AddMoney(penalty, 0, false);
			MpLog.Info($"CONTRACT {contract.Id} ended ({endReason}): penalty {penalty:F0} {payerGuid.Substring(0, Math.Min(8, payerGuid.Length))} -> "
				+ $"{receiverGuid?.Substring(0, Math.Min(8, receiverGuid.Length))}");
		}
		catch (Exception ex)
		{
			MpLog.Error($"ContractRegistry.End penalty failed: {ex.Message}");
		}
	}

	// Штраф расторжения: в реплее — записанная живая сумма (инфляция откатана),
	// в живой журналируемой операции — расчёт по текущей инфляции с записью в заголовок.
	private static double ResolvePenalty()
	{
		if (ModEntry.ReplayingJournal && MpOpContext.JournalOpPriceOrNull is double recorded)
		{
			return recorded;
		}
		double penalty = LazyManager<InflationManager>.Current.InflateExpenses(PenaltyBase);
		if (!ModEntry.ReplayingJournal)
		{
			MpOpContext.NoteJournalOpPrice(penalty);
		}
		return penalty;
	}

	/// <summary>Заполненность склада Заказчика по этому ресурсу (0..1): сумма по его складам,
	/// настроенным на ресурс. null — таких складов нет, правило не применяется.</summary>
	private static float? StockLevel(string customerGuid, int itemId)
	{
		if (StockProvider != null)
		{
			return StockProvider(customerGuid, itemId);
		}
		try
		{
			var buildings = LazyManager<BuildingManager>.Current.GetAll();
			long count = 0;
			long capacity = 0;
			bool any = false;
			for (int i = 0; i < buildings.Count; i++)
			{
				var warehouse = buildings[i] as Warehouse;
				if (warehouse == null || !warehouse.IsBuilt || warehouse.Company == null)
				{
					continue;
				}
				var storage = warehouse.Storage;
				if (storage?.Item == null || storage.Item.AssetId != itemId)
				{
					continue;
				}
				if (DepositRules.GuidOf(warehouse.Company) != customerGuid)
				{
					continue;
				}
				any = true;
				count += storage.Count;
				capacity += storage.Capacity;
			}
			return any && capacity > 0 ? (float)count / capacity : (float?)null;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ContractRegistry.StockLevel", swallowed);
			return null;
		}
	}

	/// <summary>Заполненность машины-юнита в НАЧАЛЕ визита разгрузки: пока идёт разгрузка
	/// (интервал между поставками короче VisitGapDays), возвращается прежнее значение.</summary>
	public static float VisitFill(int unitKey, int count, int capacity, double now)
	{
		lock (Gate)
		{
			float current = capacity > 0 ? Math.Min(1f, (float)count / capacity) : 1f;
			if (_unitVisit.TryGetValue(unitKey, out var visit) && now - visit.LastAt <= VisitGapDays)
			{
				// продолжение визита: разгрузка только опустошает машину, в пределах визита
				// заполненность вырасти не может. Рост — это либо дозагрузка машины, либо
				// чужой переиспользованный GetInstanceID() уничтоженного юнита (Unity
				// переиспользует ID): в обоих случаях заполненность меряем заново
				if (current <= visit.Fill)
				{
					_unitVisit[unitKey] = (now, visit.Fill);
					return visit.Fill;
				}
			}
			_unitVisit[unitKey] = (now, current);
			if (_unitVisit.Count > VisitCacheCap)
			{
				TrimVisitCache(now);
			}
			return current;
		}
	}

	// Чистка кэша визитов (вызывается из VisitFill под Gate). Сначала уходит протухшее —
	// старше VisitStaleDays; но если всё свежее (4096+ регулярно разгружающихся юнитов),
	// возраст ничего не убирает, и без второй фазы словарь рос бы без предела. Дожимаем
	// до половины капа, убирая самые старые записи: гистерезис не даёт чистке
	// срабатывать на каждой новой вставке
	private static void TrimVisitCache(double now)
	{
		var stale = new List<int>();
		foreach (var pair in _unitVisit)
		{
			if (now - pair.Value.LastAt > VisitStaleDays)
			{
				stale.Add(pair.Key);
			}
		}
		foreach (int key in stale)
		{
			_unitVisit.Remove(key);
		}
		if (_unitVisit.Count <= VisitCacheCap)
		{
			return;
		}
		var oldest = new List<KeyValuePair<int, (double LastAt, float Fill)>>(_unitVisit);
		oldest.Sort((a, b) => a.Value.LastAt.CompareTo(b.Value.LastAt));
		int keep = VisitCacheCap / 2;
		for (int i = 0; i < oldest.Count && _unitVisit.Count > keep; i++)
		{
			_unitVisit.Remove(oldest[i].Key);
		}
	}

	// Чистка кэша визитов доставки (под Gate): старые записи не нужны, а при переполнении
	// оставляем половину самых свежих — тот же гистерезис, что у кэша заполненности машин.
	private static void TrimDeliveryVisits(double now)
	{
		var stale = new List<string>();
		foreach (var pair in _deliveryVisitAt)
		{
			if (now - pair.Value > VisitStaleDays)
			{
				stale.Add(pair.Key);
			}
		}
		foreach (string key in stale)
		{
			_deliveryVisitAt.Remove(key);
		}
		if (_deliveryVisitAt.Count <= VisitCacheCap)
		{
			return;
		}
		var oldest = new List<KeyValuePair<string, double>>(_deliveryVisitAt);
		oldest.Sort((a, b) => a.Value.CompareTo(b.Value));
		int keep = VisitCacheCap / 2;
		for (int i = 0; i < oldest.Count && _deliveryVisitAt.Count > keep; i++)
		{
			_deliveryVisitAt.Remove(oldest[i].Key);
		}
	}

	/// <summary>Хост: раз в игровой день — истечение срока, потери за паузы в поставках, срыв.</summary>
	public static void TickHost()
	{
		if (!Active)
		{
			return;
		}
		double now = NowDays();
		// откат времени (смена мира/загрузка сейва) не должен вечно держать ранний выход
		if (_lastTickDay >= 0.0 && now >= _lastTickDay && now - _lastTickDay < 1.0)
		{
			return;
		}
		_lastTickDay = now;
		List<ContractRecord> snapshot = Snapshot();
		foreach (var contract in snapshot)
		{
			if (!contract.Active)
			{
				continue;
			}
			if (now >= contract.ExpiresAt)
			{
				End(contract, "expired", payerGuid: null, receiverGuid: null);
				continue;
			}
			double elapsed = Math.Max(0.0, now - contract.LastEvalAt);
			contract.LastEvalAt = now;
			double sinceDelivery = now - Math.Max(contract.LastDeliveryAt, contract.SignedAt);
			// Оценка идёт раз в игровой день, но не всегда: без хостинга и в коопе тик не
			// вызывается, и простой копился в elapsed целиком — первый тик списывал ставку за
			// все дни сразу (потеря 100 за один кадр, расторжение с неустойкой у контрактов,
			// которые посуточное правило оставило бы живыми). За одну оценку списывается только
			// то, что подтверждено на её момент: без поставки достоверно прошли последние
			// (sinceDelivery − льгота) дней, а состояние склада известно лишь на сейчас
			double gapDays = Math.Min(elapsed, Math.Max(1.0, sinceDelivery - GraceDays));
			double stockDays = Math.Min(elapsed, 1.0);
			// потери за день не складываются, а берётся наибольшая: простой и пустой склад
			// Заказчика — одна и та же беда, второй раз за неё не наказываем
			float loss = 0f;
			string reason = null;
			if (sinceDelivery > GraceDays)
			{
				loss = GapLossPerDay * (float)gapDays;
				reason = "gap";
			}
			float? stock = StockLevel(contract.CustomerGuid, contract.ItemId);
			if (stock.HasValue)
			{
				float stockLoss = 0f;
				string stockReason = null;
				if (stock.Value < StockLow)
				{
					stockLoss = StockPenaltyPerDay * (float)stockDays;
					stockReason = "stock_low";
				}
				else if (stock.Value > StockHigh)
				{
					stockLoss = StockPenaltyPerDay * (float)stockDays;
					stockReason = "stock_full";
				}
				if (stockLoss > loss)
				{
					loss = stockLoss;
					reason = stockReason;
				}
			}
			if (!contract.ScheduleFailed && contract.LastDeliveryAt > 0.0)
			{
				double typical = ContractMath.TypicalInterval(contract.VisitDays);
				if (typical > 0.0 && now - contract.LastDeliveryAt > ContractMath.ScheduleFailureThreshold(typical))
				{
					loss += ScheduleFailPenalty;
					contract.ScheduleFailed = true;
					reason ??= "schedule";
				}
			}
			if (loss > 0f)
			{
				contract.Satisfaction = Math.Max(0f, contract.Satisfaction - loss);
				contract.LastReason = reason;
				_dirty = true;
			}
			else if (contract.LastReason is "gap" or "stock_low" or "stock_full")
			{
				// причина устранена: не оставляем старую надпись. «schedule» сюда не
				// входит: штраф одноразовый, и до следующего визита (OnDelivery
				// сбрасывает ScheduleFailed) причина НЕ устранена — «delivery_ok» без
				// поставки был ложью в окне 1-2 дня до потери gap
				contract.LastReason = contract.Delivered > 0 ? "delivery_ok" : null;
				_dirty = true;
			}
			if (contract.Satisfaction <= 0f)
			{
				End(contract, "unsatisfied", payerGuid: contract.SupplierGuid, receiverGuid: contract.CustomerGuid);
			}
		}
	}

	public sealed class PersistedState
	{
		public List<ContractRecord> Contracts = new();

		public int NextId = 1;

		public Dictionary<string, Dictionary<string, double>> Deliverers = new();

		public Dictionary<string, FirstRight> FirstRights = new();

		public Dictionary<string, double> BanUntil = new();

		public Dictionary<string, string> CityClaims = new();
	}

	/// <summary>Стабильный отпечаток контрактов (стороны, ресурс, активность, срок) без
	/// плавающей удовлетворённости: она меняется чаще, чем идёт рассылка.</summary>
	public static long Fingerprint()
	{
		lock (Gate)
		{
			long hash = 23;
			var ordered = new List<ContractRecord>(_all);
			ordered.Sort((a, b) => a.Id.CompareTo(b.Id));
			foreach (var contract in ordered)
			{
				hash = hash * 31 + contract.Id;
				hash = hash * 31 + contract.ItemId;
				hash = hash * 31 + (contract.Active ? 1 : 0);
				// H-10: renew меняет только ExpiresAt; без него пропущенный broadcast
				// renew не лечился STATE-CHECK. Satisfaction намеренно не включаем —
				// она меняется слишком часто (см. комментарий выше).
				hash = hash * 31 + BitConverter.DoubleToInt64Bits(contract.ExpiresAt).GetHashCode();
				hash = hash * 31 + PositionBinary.Fnv1a(contract.SupplierGuid ?? "").GetHashCode();
				hash = hash * 31 + PositionBinary.Fnv1a(contract.CustomerGuid ?? "").GetHashCode();
			}
			var claimKeys = new List<string>(_cityClaims.Keys);
			claimKeys.Sort(StringComparer.Ordinal);
			foreach (string key in claimKeys)
			{
				hash = hash * 31 + PositionBinary.Fnv1a(key).GetHashCode();
				hash = hash * 31 + PositionBinary.Fnv1a(_cityClaims[key] ?? "").GetHashCode();
			}
			return hash;
		}
	}

	public static string SnapshotJson()
	{
		lock (Gate)
		{
			return JsonConvert.SerializeObject(new PersistedState
			{
				Contracts = _all,
				NextId = _nextId,
				Deliverers = _deliverers,
				FirstRights = _firstRight,
				BanUntil = _banUntil,
				CityClaims = _cityClaims
			});
		}
	}

	public static void LoadFromJson(string json)
	{
		try
		{
			var state = string.IsNullOrEmpty(json) ? new PersistedState() : JsonConvert.DeserializeObject<PersistedState>(json) ?? new PersistedState();
			lock (Gate)
			{
				// H-8: сейв/сетевой JSON могли прийти повреждёнными (null-запись,
				// VisitDays=null, NaN/∞ в сроках/удовлетворённости). Нормализуем до
				// сохранения в реестр, чтобы TickHost/ActiveFor не падали и не делали
				// «бессмертный» контракт.
				_all = SanitizeContracts(state.Contracts);
				int maxId = 0;
				foreach (var contract in _all)
				{
					if (contract.Id > maxId) maxId = contract.Id;
				}
				long nextId = Math.Max(1, state.NextId);
				while (nextId <= maxId || UsedIdContains(nextId)) nextId++;
				_nextId = nextId >= int.MaxValue ? int.MaxValue : (int)nextId;
				_deliverers = SanitizeDeliverers(state.Deliverers);
				_firstRight = SanitizeFirstRights(state.FirstRights);
				_banUntil = SanitizeBanUntil(state.BanUntil);
				_cityClaims = SanitizeCityClaims(state.CityClaims);
				// кэши нового мира: раньше _lastTickDay/_dayGain/_unitVisit переживали смену
				// мира в том же процессе (Clear зовётся только из LeaveSession), а guard
				// «now - _lastTickDay < 1» при откате времени вечно выходил раньше тика —
				// контракты не истекали, удовлетворённость не деградировала
				_lastTickDay = -1.0;
				_dayGain.Clear();
				_unitVisit.Clear();
				_deliveryVisitAt.Clear();
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ContractRegistry.LoadFromJson failed: {ex.Message}");
		}
	}

	public static void Clear()
	{
		lock (Gate)
		{
			ResetCoreState();
		}
	}

	private static bool UsedIdContains(long id)
	{
		for (int i = 0; i < _all.Count; i++)
		{
			if (_all[i].Id == id) return true;
		}
		return false;
	}

	private static bool Finite(double value)
	{
		return !double.IsNaN(value) && !double.IsInfinity(value);
	}

	private static Dictionary<string, Dictionary<string, double>> SanitizeDeliverers(
		Dictionary<string, Dictionary<string, double>> raw)
	{
		var result = new Dictionary<string, Dictionary<string, double>>();
		if (raw == null) return result;
		foreach (var pair in raw)
		{
			if (string.IsNullOrEmpty(pair.Key) || pair.Value == null) continue;
			var clean = new Dictionary<string, double>();
			foreach (var item in pair.Value)
			{
				if (!string.IsNullOrEmpty(item.Key) && Finite(item.Value)) clean[item.Key] = item.Value;
			}
			if (clean.Count > 0) result[pair.Key] = clean;
		}
		return result;
	}

	private static Dictionary<string, FirstRight> SanitizeFirstRights(Dictionary<string, FirstRight> raw)
	{
		var result = new Dictionary<string, FirstRight>();
		if (raw == null) return result;
		foreach (var pair in raw)
		{
			if (string.IsNullOrEmpty(pair.Key) || pair.Value == null || string.IsNullOrEmpty(pair.Value.SupplierGuid)
				|| !Finite(pair.Value.Until)) continue;
			result[pair.Key] = pair.Value;
		}
		return result;
	}

	private static Dictionary<string, double> SanitizeBanUntil(Dictionary<string, double> raw)
	{
		var result = new Dictionary<string, double>();
		if (raw == null) return result;
		foreach (var pair in raw)
		{
			if (!string.IsNullOrEmpty(pair.Key) && Finite(pair.Value)) result[pair.Key] = pair.Value;
		}
		return result;
	}

	private static Dictionary<string, string> SanitizeCityClaims(Dictionary<string, string> raw)
	{
		var result = new Dictionary<string, string>();
		if (raw == null) return result;
		foreach (var pair in raw)
		{
			if (!string.IsNullOrEmpty(pair.Key) && !string.IsNullOrEmpty(pair.Value)) result[pair.Key] = pair.Value;
		}
		return result;
	}

	private static List<ContractRecord> SanitizeContracts(List<ContractRecord> raw)
	{
		var result = new List<ContractRecord>();
		var used = new HashSet<int>();
		int nextFree = 1;
		if (raw != null)
		{
			foreach (var contract in raw)
			{
				if (contract == null) continue;
				contract.SupplierGuid ??= "";
				contract.CustomerGuid ??= "";
				contract.EndReason ??= "";
				contract.LastReason ??= "";
				contract.VisitDays ??= new List<double>();
				if (contract.VisitDays.Count > 0)
				{
					contract.VisitDays.RemoveAll(d => !Finite(d));
					contract.VisitDays.Sort();
					while (contract.VisitDays.Count > 8) contract.VisitDays.RemoveAt(0);
				}
				if (!Finite(contract.SignedAt)) contract.SignedAt = 0.0;
				if (!Finite(contract.ExpiresAt)) contract.ExpiresAt = contract.SignedAt + DurationDays;
				if (float.IsNaN(contract.Satisfaction) || float.IsInfinity(contract.Satisfaction))
					contract.Satisfaction = StartSatisfaction;
				else
					contract.Satisfaction = Math.Max(0f, Math.Min(100f, contract.Satisfaction));
				if (!Finite(contract.LastDeliveryAt)) contract.LastDeliveryAt = 0.0;
				if (!Finite(contract.LastEvalAt)) contract.LastEvalAt = contract.SignedAt;
				if (!Finite(contract.EndedAt)) contract.EndedAt = 0.0;
				if (contract.Id <= 0 || used.Contains(contract.Id))
				{
					while (nextFree < int.MaxValue && used.Contains(nextFree)) nextFree++;
					if (nextFree >= int.MaxValue) continue;
					contract.Id = nextFree;
				}
				used.Add(contract.Id);
				result.Add(contract);
			}
		}
		return result;
	}
}
