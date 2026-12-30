using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Cities;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Скоуп запроса статистики (NetMessage.StatsScope): 0 — город, 1–4 — окно
/// конкретной постройки (хост обрабатывает их одинаково; значение различает окна
/// для троттлинга запросов клиента), 5 — полный снимок новичка.</summary>
public enum StatsRequestScope : byte
{
	City = 0,
	Lab = 1,
	Warehouse = 2,
	Mine = 3,
	Device = 4,
	FullSnapshot = 5
}

/// <summary>Вид производственного счётчика (ProductionCounterDto.Kind).</summary>
public enum ProductionCounterKind : byte
{
	ItemsProduced = 0,
	ResourcesMined = 1,
	RunningCosts = 2,
	LabDaysCompleted = 3,
	LabItemsSpent = 4,
	LabMoneySpent = 5,
	ItemsStored = 6
}

// Синхронизация статистики для окон игры: типы снимка, расписание рассылки, запросы клиента.
public static partial class StatsSync
{
	public class BudgetDto
	{
		public byte CompanyId;

		public bool IsCurrent;

		public Dictionary<int, double> Items = new();
	}

	public class CounterDataDto
	{
		public long[] IntData;

		public double[] DoubleData;

		public long Lifetime;

		public double LifetimeD;

		public int Day;

		public int Index;
	}

	public class CityDemandDto
	{
		public int CityId;

		public int ItemId;

		public int Supply;

		public int Demand;

		public int Count;

		public int Capacity;

		public int Level;

		public float Satisfaction;

		public bool IsOversupplied;

		public double Price;

		public int LevelIncreaseValue;

		public int LevelDecreaseValue;

		public CounterDataDto Delivered;

		public CounterDataDto MoneyEarned;

		public CounterDataDto PriceDelta;

		public int SupplyCurrent;

		public int SupplyPrevious;

		public int SupplyPeriodIndex;

		public int SupplyLifetime;
	}

	public class ProductionCounterDto
	{
		public int BuildingId;

		public ProductionCounterKind Kind;

		public CounterDataDto Data = new();
	}

	public class CityCountersDto
	{
		public int CityId;

		public CounterDataDto Buildings;

		public CounterDataDto BuildingsRemoved;

		public CounterDataDto Population;

		public CounterDataDto Delivered;

		public CounterDataDto MoneyEarned;

		public CounterDataDto PassengersGenerated;

		public CounterDataDto PassengersSpawned;

		public CounterDataDto PassengersDespawned;

		public CounterDataDto PassengersArrived;

		public CounterDataDto PassengersSelfArrived;
	}

	public class StatsSyncDto
	{
		public List<BudgetDto> Budgets = new();

		public List<CityDemandDto> CityDemands = new();

		public List<ProductionCounterDto> ProductionCounters = new();

		public List<CityCountersDto> CityCounters = new();
	}

	private static float _lastSendTime;

	// забывается вместе с сетевой игрой: поле в State отдельно сбрасывать не нужно
	private sealed class State
	{
		internal readonly Dictionary<string, string> LastBudgetKey = new();

		internal readonly Dictionary<string, string> LastDemandKey = new();

		internal readonly Dictionary<string, string> LastProdCounterKey = new();

		internal readonly Dictionary<int, string> LastCityCountersKey = new();

		internal readonly Dictionary<string, float> LastStatsRequestAt = new();

		internal float LastFullBaselineAt = -999f;

		// Фаза 7A: новичок запрашивает ПОЛНЫЙ снимок статистики после готовности мира
		// (восстановление по запросу, план) — не ждёт 60-с базовой линии; повтор через 30 с
		// закрывает потерю первого ответа
		internal float FullStatsRequestedAt = -999f;

		// ИТОГОВЫЙ счётчик запросов за сессию — фактический ограничитель тяги.
		// Прежний _fullStatsAttempts (удалён как write-only) не годился: его
		// обнулял StatsSync.Apply по непустым Budgets (L-129), а при активной
		// экономике бюджеты меняются в каждой 10-с дельте (CaptureBudgetWithDedup
		// отсекает только НЕизменившиеся) — сброс срабатывал каждые ~10 с, и
		// «attempts < 3» позволяло тянуть полный снимок (~95 КБ) каждые ~30 с
		// неограниченно долго, хотя полные данные клиенту уже приходят push-ом
		// по готовности (HandleCase_ClientReady → SendFullSnapshotToPeer) и 60-с
		// базовыми линиями. Сброс итога — только ResetCache (новая сессия).
		internal int FullStatsTotalRequests;
	}

	private static readonly SessionData<State> Session = new();

	// Фаза 7A: адресный полный снимок (скоуп 5) идёт с обходом дедупа — ключи не читаются
	// и не пишутся: рассылка остальным остаётся дельтой, кэш не ломается (требование плана)
	private static bool _bypassDedup;

		// раньше нигде не было видно фактического размера
	// и доли двойной JSON-сериализации (StatsSyncDto -> строка -> ещё раз внутри NetMessage)
	public static long LastBroadcastJsonBytes;

	public static long LastBroadcastEnvelopeBytes;

	public static float LastEncodeMs;

	public static void TickHost()
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && net.IsHost && net.HasAudience())
			{
				float now = Time.unscaledTime;
				if (now - _lastSendTime >= 10f)
				{
					_lastSendTime = now;
					Send();
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"StatsSync.TickHost failed: {ex.Message}");
		}
	}

	public static void Send()
	{
		float now = Time.realtimeSinceStartup;
		try
		{
			bool sendBaseline = BaselineDue();
			var stats = new StatsSyncDto();
			// БЮДЖЕТНЫЙ ДЕДУП ЖИВЁТ ТОЛЬКО НА БАЗОВОЙ ЛИНИИ (верификация 
			// №1): безусловный bypass в периодическом канале убивал фазу 7A — полная
			// бюджетная секция летела каждому пиру каждые 10 с. BaselineDue при
			// flag=true уже чистит сигнатурные кэши — дедуп естественно пропускает всё
			// и ЗАПОЛНЯЕТ кэш. Байпас здесь не нужен и вреден (L-127): с ним кэш
			// бюджетов оставался пустым после базовой линии, и полная секция повторно
			// улетала на следующем 10-с тике. Байпас остаётся только в адресных
			// снимках (SendFullSnapshotToPeer/SendTargeted), где кэш писать нельзя
			CaptureBudgets(stats);
			CaptureCityDemands(stats);
			CaptureProductionCounters(stats);
			CaptureCityCounters(stats);
			var net = ModEntry.Net;
			if (net != null && net.IsActive && net.IsHost && net.HasAudience())
			{
				string statsJson = MpJson.Serialize(stats);
				string envelopeJson = MpJson.Serialize(new NetMessage
				{
					Type = MsgType.StatsSync,
					StatsJson = statsJson,
					WorldInstanceId = MultiplayerState.WorldInstanceId,
					CaptureSeq = StaleGuard.NextOutgoing()
				});
				// .Length — счётчик UTF-16 code units, не байт на проводе; при кириллице
				// (родная локаль этого мода) давал заниженную оценку почти вдвое
				LastBroadcastJsonBytes = Encoding.UTF8.GetByteCount(statsJson);
				LastBroadcastEnvelopeBytes = Encoding.UTF8.GetByteCount(envelopeJson);
				if (sendBaseline)
				{
					// 069-F4: повторная сериализация четырёх секций ради «долей секций» (Фаза
					// 7A, п.1) снята — решение «типизированный DTO против JSON-в-JSON» принято;
					// она удваивала работу сериализации и мусор кадра базовой линии.
					// 069-F3: замер encode берём локально: LastEncodeMs обновится в finally
					// только после рассылки, и в строку «encode=» попадало время ПРЕДЫДУЩЕЙ
					// итерации (в первой — 0.0)
					float encodeMs = (Time.realtimeSinceStartup - now) * 1000f;
					MpLog.Info($"STATS SYNC: полная линия total={LastBroadcastJsonBytes}B envelope={LastBroadcastEnvelopeBytes}B | encode={encodeMs:0.0}ms");
				}
				net.Broadcast(envelopeJson);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"StatsSync.Send failed: {ex.Message}");
		}
		finally
		{
			LastEncodeMs = (Time.realtimeSinceStartup - now) * 1000f;
		}
	}

	private static CounterDataDto IntCd((long[] data, long lifetime, int day, int index) read)
	{
		return ToCounterDto(read.data, null, read.lifetime, 0.0, read.day, read.index);
	}

	private static CounterDataDto DblCd((double[] data, double lifetime, int day, int index) read)
	{
		return ToCounterDto(null, read.data, 0, read.lifetime, read.day, read.index);
	}

	private static long ArrayHash(long[] data)
	{
		long hash = 17;
		if (data == null)
		{
			return hash;
		}
		for (int i = 0; i < data.Length; i++)
		{
			hash = hash * 31 + data[i];
		}
		return hash;
	}

	private static long ArrayHash(double[] data)
	{
		long hash = 17;
		if (data == null)
		{
			return hash;
		}
		for (int i = 0; i < data.Length; i++)
		{
			hash = hash * 31 + data[i].GetHashCode();
		}
		return hash;
	}

	private static CounterDataDto ToCounterDto(long[] intData, double[] doubleData, long lifetime, double lifetimeD, int day, int index)
	{
		return new CounterDataDto
		{
			IntData = intData,
			DoubleData = doubleData,
			Lifetime = lifetime,
			LifetimeD = lifetimeD,
			Day = day,
			Index = index
		};
	}

	private static object GetPrivateField(object obj, string name)
	{
		try
		{
			return obj.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(obj);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("StatsSync.GetPrivateField: obj.GetType", swallowed);
			return null;
		}
	}

	/// <summary>Полный снимок конкретному новому пиру. Обычный Send()
	/// дедуплицирует по ОБЩЕМУ на сессию кэшу сигнатур — новичок не имеет своей копии этого
	/// кэша, поэтому получал бы только то, что изменится ПОСЛЕ его входа (до 60с пусто, пока
	/// не сработает периодический BaselineDue()). Кэш дедупликации здесь не трогаем — иначе
	/// пришлось бы разослать полный снимок и всем уже синхронным пирам.</summary>
	public static void SendFullSnapshotToPeer(int peerKey)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost)
			{
				return;
			}
			var stats = new StatsSyncDto();
			_bypassDedup = true;
			try
			{
				CaptureBudgets(stats);
			}
			finally
			{
				_bypassDedup = false;
			}
			var cities = Manager<CityManager>.Current.Cities;
			for (int i = 0; i < cities.Count; i++)
			{
				var city = cities[i];
				if (city == null)
				{
					continue;
				}
				CaptureCityDemandsOne(stats, city);
				var counters = CaptureCityCountersOne(city);
				if (counters != null)
				{
					stats.CityCounters.Add(counters);
				}
			}
			var production = BuildingRegistry.Production;
			for (int i = 0; i < production.Count; i++)
			{
				CaptureProductionCountersOne(stats, production[i]);
			}
			string json = MpJson.Serialize(stats);
			NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
			{
				Type = MsgType.StatsSync,
				StatsJson = json,
				WorldInstanceId = MultiplayerState.WorldInstanceId,
				CaptureSeq = StaleGuard.NextOutgoing()
			}));
			MpLog.Info($"StatsSync: full snapshot sent to peer {peerKey} ({Encoding.UTF8.GetByteCount(json)} bytes JSON)");
		}
		catch (Exception ex)
		{
			MpLog.Error($"StatsSync.SendFullSnapshotToPeer failed: {ex.Message}");
		}
	}

	public static void SendTargeted(NetMessage req, int peerKey)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience() || req == null)
			{
				return;
			}
			var stats = new StatsSyncDto();
			bool hasSnapshotData = false;
			switch (req.StatsScope)
			{
				case StatsRequestScope.FullSnapshot:
					{
						// Фаза 7A: ПОЛНЫЙ снимок по запросу новичка — адресно, с обходом дедуп-кэша
						// (ключи не читаются и не пишутся → следующая рассылка остальным остаётся
						// дельтой, кэш не ломается — требование плана)
						_bypassDedup = true;
						try
						{
							CaptureBudgets(stats);
							CaptureCityDemands(stats);
							CaptureProductionCounters(stats);
							CaptureCityCounters(stats);
						}
						finally
						{
							_bypassDedup = false;
						}
						hasSnapshotData = stats.Budgets.Count + stats.CityDemands.Count
							+ stats.ProductionCounters.Count + stats.CityCounters.Count > 0;
						break;
					}
				case StatsRequestScope.City:
					{
						var city = Manager<CityManager>.Current.FindById(req.StatsTargetId);
						if (city != null)
						{
							var counters = CaptureCityCountersOne(city);
							if (counters != null)
							{
								stats.CityCounters.Add(counters);
								hasSnapshotData = true;
							}
							CaptureCityDemandsOne(stats, city);
							hasSnapshotData = hasSnapshotData || stats.CityDemands.Count > 0;
						}
						break;
					}
				case StatsRequestScope.Lab:
				case StatsRequestScope.Warehouse:
				case StatsRequestScope.Mine:
				case StatsRequestScope.Device:
					{
						var building = FindBuildingById(req.StatsTargetId);
						if (building != null)
						{
							// 069-F7: проверка владения здесь снята как ложная защита — те же
							// счётчики уже доставляются всем пирам без фильтра компании
							// (периодический Send → CaptureProductionCounters, полный снимок
							// новичку SendFullSnapshotToPeer и скоуп FullSnapshot здесь же),
							// а клиент применяет их без разбора компании: производственная
							// статистика в этой архитектуре общедоступна. Точечный отказ
							// «STATS-DENIED» только оставлял окну чужой постройки протухшие
							// данные до следующей 10-с рассылки. Скрытие чужих счётчиков —
							// персонализация ВСЕХ каналов сразу (дизайн-решение, не точечный
							// фикс); изменение чужих объектов по-прежнему гейтится
							// OwnershipPolicy.CanModify в путях модификации
							CaptureProductionCountersOne(stats, building);
							hasSnapshotData = stats.ProductionCounters.Count > 0;
						}
						break;
					}
			}
			if (hasSnapshotData)
			{
				NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
				{
					Type = MsgType.StatsSync,
					StatsJson = MpJson.Serialize(stats),
					WorldInstanceId = MultiplayerState.WorldInstanceId,
					CaptureSeq = StaleGuard.NextOutgoing()
				}));
				MpLog.Dbg($"StatsRequest: скоуп {req.StatsScope} id {req.StatsTargetId} -> peer {peerKey}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendTargeted: {ex.Message}");
		}
	}

	public static void ClientRequestFullIfNeeded()
	{
		try
		{
			var net = ModEntry.Net;
			// ворота готовности (L-129): Ready клиент получает только после загрузки
			// мира (AnnounceClientReady) — раньше запросы летели с первого кадра
			// подключения и снимок применялся бы в недогруженный мир.
			// Лимит — ИТОГ за сессию (_fullStatsTotalRequests), не сбрасывается
			// входящими данными (обоснование — у объявления поля)
			if (net == null || !net.IsActive || net.IsHost
				|| SessionController.State != SessionState.Ready
				|| Session.Current.FullStatsTotalRequests >= 3 || Time.unscaledTime - Session.Current.FullStatsRequestedAt < 30f)
			{
				return;
			}
			Session.Current.FullStatsRequestedAt = Time.unscaledTime;
			Session.Current.FullStatsTotalRequests++;
			net.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.StatsRequest,
				StatsScope = StatsRequestScope.FullSnapshot
			}));
			MpLog.Dbg($"STATS: запрошен полный снимок (попытка {Session.Current.FullStatsTotalRequests}/3 за сессию)");
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"StatsSync.ClientRequestFullIfNeeded: {ex.Message}");
		}
	}

	public static void ResetCache()
	{
		Session.Reset();
	}

	public static void Request(StatsRequestScope scope, int targetId)
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && !net.IsHost)
			{
				float now = Time.unscaledTime;
				string key = $"{(byte)scope}:{targetId}";
				if (!Session.Current.LastStatsRequestAt.TryGetValue(key, out var lastAt) || now - lastAt >= 2f)
				{
					Session.Current.LastStatsRequestAt[key] = now;
					// хост ищет город по своей нумерации: локальный номер расходится с ней
					// после открытия региона (как у штаб-квартиры и кусков путей)
					int hostTargetId = scope == StatsRequestScope.City ? CityIdMap.ToHost(targetId) : targetId;
					net.SendToHost(MpJson.Serialize(new NetMessage
					{
						Type = MsgType.StatsRequest,
						StatsScope = scope,
						StatsTargetId = hostTargetId
					}));
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"StatsSync.Request failed: {ex.Message}");
		}
	}

	private static void SetPrivateField(object obj, string name, object value)
	{
		try
		{
			var field = obj.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
			if (field != null)
			{
				field.SetValue(obj, Convert.ChangeType(value, field.FieldType));
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"StatsSync.SetPrivateField failed: {ex.Message}");
		}
	}

	private static void SetPrivatePropertySetter(object obj, string name, object value)
	{
		try
		{
			var property = obj.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (property == null)
			{
				MpLog.Error($"StatsSync: property '{name}' not found on {obj.GetType().Name}");
				return;
			}
			var setMethod = property.GetSetMethod(nonPublic: true);
			if (setMethod == null)
			{
				MpLog.Error($"StatsSync: property '{name}' has no setter");
				return;
			}
			setMethod.Invoke(obj, new object[] { Convert.ChangeType(value, property.PropertyType) });
		}
		catch (Exception ex)
		{
			MpLog.Error($"StatsSync: SetPrivatePropertySetter('{name}'): {ex.Message}");
		}
	}

	private static void SetPrivateBool(object obj, string name, bool value)
	{
		try
		{
			var property = obj.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
			if (property != null && property.CanWrite)
			{
				property.SetValue(obj, value, null);
			}
			else
			{
				SetPrivateField(obj, $"_{char.ToLower(name[0])}{name.Substring(1)}", value);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"StatsSync.SetPrivateBool failed: {ex.Message}");
		}
	}

	private static Building FindBuildingById(int id)
	{
		try
		{
			// игровой словарь _idToBuilding даёт O(1) вместо обхода всех компаний×зданий;
			// на клиенте полный снимок применял счётчики за O(счётчики×здания).
			// FindById возвращает null по отсутствующему id — тот же контракт, что был здесь
			return LazyManager<BuildingManager>.Current.FindById(id);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"StatsSync.FindBuildingById failed: {ex.Message}");
		}
		return null;
	}

	private static Item FindItemById(int assetId)
	{
		try
		{
			// игровой словарь _assets даёт O(1) вместо обхода всех предметов:
			// каждый спрос применялся за O(предметы). TryGet ещё и развязывает
			// легаси-id (RegisterBinding), чего линейный поиск не делал;
			// по отсутствующему id — false, тот же контракт null, что был здесь
			return Manager<AssetLibrary>.Current.TryGet<Item>(assetId, out var item) ? item : null;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"StatsSync.FindItemById failed: {ex.Message}");
		}
		return null;
	}
}
