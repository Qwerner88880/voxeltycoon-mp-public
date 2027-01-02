using VoxelTycoonMP.Ui;
using VoxelTycoon.Deposits;
using System;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Researches;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Команды с деньгами и правами компании: исследование в лаборатории, покупка региона, отвязка машины от маршрута.
public static class EconomyIntents
{
	public static bool Applying;

	public static void SendUnlink(Vehicle vehicle)
	{
		SendIntent(new NetMessage
		{
			Type = MsgType.RouteUnlinkIntent,
			VehicleId = vehicle.Id
		}, Permissions.Vehicles, "mp_act_unassign_vehicle");
	}

	private static void ApplyUnlink(NetMessage msg)
	{
		try
		{
			var vehicle = VehicleSync.FindByIdSafe(msg.VehicleId);
			if (vehicle == null)
			{
				// другой игрок успел продать машину: это отказ, а не сбой с откатом
				MpOpContext.Reject("vehicle_not_found");
				return;
			}
			if (vehicle.Route == null)
			{
				return;
			}
			if (ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.IsHost)
			{
				// без IsSeparate: CanModify сначала проверяет PersonalAuthorshipOnly, и в coop
				// проверка компании тривиальна — гард просто выключал личный режим в общем режиме
				var actor = MpOpContext.ActorCompany();
				if (!OwnershipPolicy.CanModify(actor, vehicle))
				{
					MpLog.Info($"OWNERSHIP-DENIED unlink: vehicle {vehicle.Id} is foreign to actor '{actor?.Name ?? "<unresolved>"}'");
					MpOpContext.Reject(actor == null ? "no_company_assignment" : OwnershipPolicy.DenyReason(actor, vehicle));
					return;
				}
			}
			var route = vehicle.Route;
			bool isHost = ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.IsHost;
			// VT205-09/18: отвязка машины от маршрута не имеет инверсии — без пометки
			// исключение в Unset/SendRoute «откатывалось» пустым журналом (Rollback==true).
			MutationJournal.NoteUncovered("route unlink; not invertible");
			route.Unset(vehicle);
			if (isHost && !route.IsDead && route.Vehicles.Count > 0)
			{
				RouteSync.SendRoute(route, removed: false);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyUnlink failed: {ex}");
			MpOpContext.NotePartialApply($"route_apply_error: {ex.Message}");
		}
	}

	public static void SendLabResearch(Lab lab, Research research)
	{
		SendIntent(new NetMessage
		{
			Type = MsgType.LabResearchIntent,
			LabRef = BuildCapture.RefOf(lab),
			ResearchId = research?.AssetId ?? 0
		}, Permissions.Research, "mp_act_research");
	}

	private static void ApplyLabResearch(NetMessage msg)
	{
		try
		{
			var building = BuildCapture.FindByRef(msg.LabRef);
			var lab = building as Lab;
			if (lab == null)
			{
				MpOpContext.Reject("no_lab");
				return;
			}
			bool isHost = ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.IsHost;
			// ResearchId=0 — не выбор исследования, а пустой id. Раньше 0 считался «снять»
			// и null уходил в Lab.set_Research: сеттер успевал сбросить State/_research и
			// падал в RequestItems (Research.GetItemsPerDay), а пустой MutationJournal
			// «честно» откатывал операцию — ack Rejected без MpTaint, лаба на хосте снята,
			// клиенты видят старое исследование. Отклоняем до любой мутации. Клиентский
			// broadcast с 0 (SendAllLabResearch шлёт его для пустой лабы) и запись реплея —
			// безопасный no-op: в сеттер null не попадает.
			if (msg.ResearchId == 0)
			{
				if (isHost && !ModEntry.ReplayingJournal)
				{
					MpLog.Info("RESEARCH-DENIED: research id 0 (empty selection)");
					MpOpContext.Reject("research_not_unlocked");
				}
				return;
			}
			// сверка через OwnershipPolicy: личный режим авторства проверяется ДО ветки coop,
			// поэтому гард IsSeparate здесь просто отключал его в общем режиме.
			// Только у ХОСТА: клиент применяет уже подтверждённое хостом исследование, а «актёр» у него — не автор
			// действия. С проверкой клиент отказывал хосту в исследовании в СВОЕЙ лаборатории
			// («OWNERSHIP-DENIED lab research: 'Company SalamandraYT' lab, actor 'Voxel Inc.'», плейтест 15.10).
			if (isHost)
			{
				var owner = CompanyRegistry.OwnerOf(lab);
				var actor = MpOpContext.ActorCompany();
				var byAuthorship = OwnershipPolicy.CanModify(actor, lab);
				// fail-closed: владелец не разрешился (Company==null у здания или id нет
				// в реестре) — отказ, а не «общая лаборатория»: вместе с Public-веткой
				// CanModify бесхозную лабораторию в separate исследовал любой актор
				var byCompany = owner != null && actor != null && string.Equals(owner.Guid, actor.Guid, StringComparison.Ordinal);
				if (!byAuthorship || !byCompany)
				{
					MpLog.Info($"OWNERSHIP-DENIED lab research: '{owner?.Name ?? "?"}' lab, actor '{actor?.Name ?? "?"}'");
					MpOpContext.Reject(OwnershipPolicy.DenyReason(actor, lab));
					return;
				}
			}
			Research research = null;
			var researches = LazyManager<ResearchManager>.Current.GetAll();
			for (int i = 0; i < researches.Count; i++)
			{
				if (researches[i].AssetId == msg.ResearchId)
				{
					research = researches[i];
					break;
				}
			}
			// Неизвестный ResearchId не должен молча работать как «снять»: research=null
			// проскакивал валидацию ниже, и lab.Research=null гасил текущее исследование
			// вместо отказа. Как и валидация ниже, проверка только у живого хоста:
			// клиент применяет подтверждённое хостом, реплей доверяет журналу.
			if (isHost && !ModEntry.ReplayingJournal && research == null)
			{
				MpLog.Info($"RESEARCH-DENIED: unknown research id {msg.ResearchId}");
				MpOpContext.Reject("research_not_unlocked");
				return;
			}
			// null в Lab.Research — всегда NRE после частичной мутации (см. выше), поэтому
			// даже на клиенте/в реплее не пускаем его в сеттер. На клиенте это no-op (в
			// норме хост не шлёт неизвестный id), в реплее — потеря записи, а не тихий успех.
			if (research == null)
			{
				if (ModEntry.ReplayingJournal)
				{
					MpOpContext.NotePartialApply($"lab_research_error: unknown research id {msg.ResearchId}");
				}
				return;
			}
			// Доступность на хосте (клиент применяет уже подтверждённое): сеттер игры
			// не валидирует, и изменённый клиент проводил ЛЮБОЙ ResearchId — минуя
			// пререквизиты дерева и уже завершённые. Реплей доверяет журналу.
			// Критерий — как в выборе UI игры (категория White): не завершено и все
			// родители дерева завершены. ResearchHelper.IsUnlocked здесь не годится:
			// это тот же IsCompleted (в separate — по компании актора), и повторная
			// проверка тем же предикатом отвергала каждое НОВОЕ исследование.
			if (isHost && research != null && !ModEntry.ReplayingJournal)
			{
				var actorCompany = MpOpContext.ActorCompany();
				string actorGuid = actorCompany != null ? CompanyRegistry.ByGameId(actorCompany.CompanyId)?.Guid : null;
				// coop: при неотдельном режиме CompanyResearch сам отвечает по общему списку игры
				bool alreadyCompleted = CompanyResearch.IsCompleted(actorGuid, research.AssetId);
				Research lockedParent = null;
				if (!alreadyCompleted)
				{
					// незапатченный список родителей дерева: патч GetLockedParentResearches
					// на хосте решает по компании MainRecord, а не актора
					var parents = research.GetParentResearches();
					for (int i = 0; i < parents.Count; i++)
					{
						if (!CompanyResearch.IsCompleted(actorGuid, parents[i].AssetId))
						{
							lockedParent = parents[i];
							break;
						}
					}
				}
				if (alreadyCompleted || lockedParent != null)
				{
					string denyReason = alreadyCompleted ? "already completed" : $"locked parent {lockedParent.AssetId}";
					MpLog.Info($"RESEARCH-DENIED: research {msg.ResearchId} ({denyReason}) for actor '{actorCompany?.Name ?? "?"}'");
					MpOpContext.Reject("research_not_unlocked");
					return;
				}
			}
			Applying = true;
			try
			{
				// Lab.Research не имеет инверсии в MutationJournal: при сбое сеттера/
				// рассылки после мутации пустой журнал не должен выдавать «успешный откат».
				MutationJournal.NoteUncovered("lab research; not invertible");
				lab.Research = research;
			}
			finally
			{
				Applying = false;
			}
			if (isHost)
			{
				ModEntry.Net.Broadcast(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.LabResearchIntent,
					LabRef = msg.LabRef,
					ResearchId = msg.ResearchId
				}));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyLabResearch failed: {ex}");
			MpOpContext.NotePartialApply($"lab_research_error: {ex.Message}");
		}
	}

	public static void SendAllLabResearch()
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience())
			{
				return;
			}
			var buildings = LazyManager<BuildingManager>.Current.GetAll();
			for (int i = 0; i < buildings.Count; i++)
			{
				var building = buildings[i];
				var lab = building as Lab;
				if (lab != null)
				{
					net.Broadcast(MpJson.Serialize(new NetMessage
					{
						Type = MsgType.LabResearchIntent,
						LabRef = BuildCapture.RefOf(lab),
						ResearchId = lab.Research?.AssetId ?? 0
					}));
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendAllLabResearch failed: {ex.Message}");
		}
	}

	public static void SendRegionUnlock(Region region)
	{
		SendIntent(new NetMessage
		{
			Type = MsgType.RegionUnlockIntent,
			RegionId = region.Id,
			// свою компанию — для краш-реплея хоста: там пир актора уже не резолвится,
			// и запись журнала с этим полем — единственный источник плательщика
			CompanyId = (byte)(Company.Current != null ? Company.Current.Id : 0)
		}, Permissions.RegionLicense, "mp_act_unlock_region");
	}

	// Покупка региона. Регион ещё закрыт — хост списывает цену и открывает его всем. Регион уже
	// открыт — в режиме раздельных компаний это покупка ещё одной лицензии на него.
	private static void ApplyRegionUnlock(NetMessage msg)
	{
		try
		{
			var regionManager = Manager<RegionManager>.Current;
			var region = FindRegion(regionManager.Regions, msg.RegionId);
			if (region == null)
			{
				MpOpContext.Reject("no_region");
				return;
			}
			double regionPrice = RegionPriceForOperation(region);
			if (region.State == RegionState.Unlocked)
			{
				ApplyExtraLicense(msg, regionPrice);
				return;
			}
			// Открыть можно только видимый регион: у Hidden ещё не заполнена Area, поэтому
			// Price == 0, и изменённый клиент открывал скрытые регионы бесплатно, а каждое
			// открытие создаёт новое кольцо Hidden — цепочкой весь мир. Лицензия на уже
			// открытый регион идёт веткой выше. Проверка до ChargeRegionPrice/UnlockRegion;
			// у клиента и в реплее регион к этому моменту тоже Visible (тот же порядок открытий).
			if (region.State != RegionState.Visible)
			{
				MpLog.Info($"REGION-DENIED: region {msg.RegionId} is {region.State}, not visible");
				MpOpContext.Reject("no_region");
				return;
			}
			// Проверка соседства ДО денег: иначе UnlockRegion бросит после ChargeRegionPrice.
			if (!RegionUnlockable(regionManager, region, msg.RegionId))
			{
				return;
			}
			// HostApplySide: краш-реплей идёт до BeginHosting и должен списывать
			// лицензию как хост; бродкасты — только живому хосту с аудиторией
		bool hostSide = ModEntry.HostApplySide;
		if (hostSide && !ChargeRegionPrice(msg, regionPrice))
		{
			return;
		}
			if (!hostSide && CompanyRegions.IsSeparateActive && !string.IsNullOrEmpty(msg.CompanyGuid))
			{
				CompanyRegions.Grant(msg.CompanyGuid, msg.RegionId);
			}
			bool applying = Applying;
			Applying = true;
			try
			{
				// закрыть регион обратно нельзя: после сбоя вернуть деньги значило бы отдать его даром
				MutationJournal.NoteResearchOrRegion("region unlock");
				regionManager.UnlockRegion(region);
				// GenerateChunks() убран из публичного API игры (обновление игры
				// UnlockRegion теперь сам помечает чанки через приватный
				// MarkRegionChunksDirty — ручной вызов был избыточен и больше не компилируется
			}
			finally
			{
				Applying = applying;
			}
			if (!hostSide)
			{
				return;
			}
			string localGuid = null;
			if (CompanyRegions.IsSeparateActive)
			{
				var localCompany = PayerCompanyOf();
				localGuid = localCompany == null ? null : CompanyRegistry.ByGameId(localCompany.Id)?.Guid;
				if (!string.IsNullOrEmpty(localGuid))
				{
					CompanyRegions.Grant(localGuid, msg.RegionId);
				}
			}
			if (!ModEntry.ReplayingJournal && ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.HasAudience())
			{
				ModEntry.Net.Broadcast(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.RegionUnlockIntent,
					RegionId = msg.RegionId,
					CompanyGuid = localGuid
				}));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyRegionUnlock failed: {ex}");
			MpOpContext.NotePartialApply($"region_unlock_error: {ex.Message}");
		}
	}

	private static Region FindRegion(ImmutableList<Region> regions, int regionId)
	{
		for (int i = 0; i < regions.Count; i++)
		{
			if (regions[i].Id == regionId)
			{
				return regions[i];
			}
		}
		return null;
	}

	// Обновление 25.12: Visible открывается только соседним с уже открытым (CanUnlock).
	private static bool RegionUnlockable(RegionManager regionManager, Region region, int regionId)
	{
		if (regionManager.CanUnlock(region))
		{
			return true;
		}
		MpLog.Info($"REGION-DENIED: region {regionId} is not adjacent to an unlocked region");
		MpOpContext.Reject("no_region");
		return false;
	}

	// Цена региона: в реплее — записанная живая (инфляция/Area откатаны к сейву),
	// в живой журналируемой операции — текущая с записью в заголовок журнала.
	private static double RegionPriceForOperation(Region region)
	{
		if (ModEntry.ReplayingJournal)
		{
			return MpOpContext.JournalOpPriceOrNull ?? region.Price;
		}
		double price = region.Price;
		if (MpOpContext.CurrentOpSeq != 0)
		{
			MpOpContext.NoteJournalOpPrice(price);
		}
		return price;
	}

	// Регион уже открыт. Клиент: запомнить лицензию компании из сообщения хоста.
	// Хост (раздельные компании): продать компании актора ещё одну лицензию и разослать.
	// Краш-реплей повторяет продажу как хост: раньше оба гарда требовали живой Net,
	// и вторая лицензия не восстанавливалась — сейв возвращал деньги, Grant терялся.
	private static void ApplyExtraLicense(NetMessage msg, double regionPrice)
	{
		if (ModEntry.Net != null
			&& ModEntry.Net.IsActive
			&& !ModEntry.Net.IsHost
			&& CompanyRegions.IsSeparateActive
			&& !string.IsNullOrEmpty(msg.CompanyGuid))
		{
			CompanyRegions.Grant(msg.CompanyGuid, msg.RegionId);
		}
		// HostApplySide (не Net.IsHost): реплей идёт до BeginHosting и должен списывать
		// и выдавать лицензию как хост; бродкаст ниже — только живому хосту с аудиторией
		if (!ModEntry.HostApplySide || !CompanyRegions.IsSeparateActive)
		{
			return;
		}
		var company = PayerCompanyOf();
		if (company == null)
		{
			MpOpContext.Reject("no_company_assignment");
			return;
		}
		// вторая лицензия уже выдана — не списываем повторно:
		// дабл-клик по Unlock покупал одну и ту же лицензию дважды
		string ownedGuid = CompanyRegistry.ByGameId(company.Id)?.Guid;
		if (!string.IsNullOrEmpty(ownedGuid) && CompanyRegions.HasLicense(ownedGuid, msg.RegionId))
		{
			MpOpContext.Reject("already_licensed");
			return;
		}
		if (ModEntry.BalanceChecked && !company.HasEnoughMoney(regionPrice))
		{
			MpOpContext.Reject("no_money_region");
			return;
		}
		// запись раньше списания: AddMoney сначала меняет баланс и только потом может упасть
		MutationJournal.NoteMoney(regionPrice, company.Id, 0);
		company.AddMoney(0.0 - regionPrice, 0, false);
		string companyGuid = CompanyRegistry.ByGameId(company.Id)?.Guid;
		if (!string.IsNullOrEmpty(companyGuid))
		{
			// отката у лицензии нет: вернуть одни деньги значило бы отдать её даром
			MutationJournal.NoteUncovered("second licence; not invertible");
			CompanyRegions.Grant(companyGuid, msg.RegionId);
		}
		// в реплее Net отсутствует — бродкаст только живому хосту с аудиторией
		if (!ModEntry.ReplayingJournal && ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.HasAudience())
		{
			ModEntry.Net.Broadcast(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.RegionUnlockIntent,
				RegionId = msg.RegionId,
				CompanyGuid = companyGuid
			}));
		}
		MpLog.Info($"REGION second license sold to {companyGuid ?? "?"}");
	}

	// Компания плательщика покупки — только доверенный контекст операции
	// (живой пир или заголовок журнальной записи), не CompanyId из JSON.
	private static Company PayerCompanyOf()
	{
		return CompanyRegistry.GameCompany(MpOpContext.ActorCompany());
	}

	// Хост: списать цену региона с компании актора (в общем режиме — с текущей компании).
	// false = отказ (нет компании или денег).
	private static bool ChargeRegionPrice(NetMessage msg, double regionPrice)
	{
		Company payer;
		if (CompanyRegistry.IsSeparate)
		{
			payer = PayerCompanyOf();
			if (payer == null)
			{
				MpOpContext.Reject("no_company_assignment");
				return false;
			}
		}
		else
		{
			payer = Company.Current;
		}
		if (payer == null || ModEntry.BalanceChecked && !payer.HasEnoughMoney(regionPrice))
		{
			MpLog.Info($"REGION-DENIED: price {regionPrice:F0} unaffordable");
			MpOpContext.Reject("no_money_region");
			return false;
		}
		// запись раньше списания: AddMoney сначала меняет баланс и только потом может упасть.
		// Вернутся деньги, только пока регион закрыт: открытие помечает операцию неоткатной
		MutationJournal.NoteMoney(regionPrice, payer.Id, 0);
		payer.AddMoney(0.0 - regionPrice, 0, false);
		return true;
	}

	/// <summary>Покупка места на месторождении: клиент шлёт хосту, хост применяет сам.</summary>
	public static void PurchaseDepositSlot(int depositId)
	{
		var net = ModEntry.Net;
		// ветка клиента — по роли (net.IsHost), а не по IsActive: в окне разрыва
		// соединения (net есть, но !IsActive, до обнуления Net) локальное применение
		// списывало бы деньги и писало DepositClaims в обход хоста. SendIntent в этом
		// состоянии молча отбросит отправку — как у остальных интентов пакета
		if (net != null && !net.IsHost)
		{
			SendIntent(new NetMessage
			{
				Type = MsgType.DepositSlotIntent,
				DepositSlotDepositId = depositId,
				// свою компанию — для краш-реплея хоста (как у RegionUnlockIntent)
				CompanyId = (byte)(Company.Current != null ? Company.Current.Id : 0)
			}, Permissions.RegionLicense, "mp_act_buy_deposit_slot");
			return;
		}
		// хост (или соло): без сетевого контекста — своя компания
		var company = Company.Current;
		ApplyDepositSlotFor(depositId, company);
	}

	private static void ApplyDepositSlot(NetMessage msg)
	{
		if (!ModEntry.HostApplySide)
		{
			return;
		}
		var company = PayerCompanyOf();
		if (company == null)
		{
			MpOpContext.Reject("no_company_assignment");
			return;
		}
		ApplyDepositSlotFor(msg.DepositSlotDepositId, company, rejectViaContext: true);
	}

	// Хост: проверка, списание, учёт покупки, рассылка. Цена — 500k × номер покупки этой
	// компании на этом месторождении (внутренние деньги игры — доллары, показ конвертирует игра).
	private static void ApplyDepositSlotFor(int depositId, Company company, bool rejectViaContext = false)
	{
		try
		{
			string guid = DepositRules.GuidOf(company);
			Deposit deposit = null;
			var depositManagerForSlot = Manager<DepositManager>.Current;
			var all = depositManagerForSlot != null ? depositManagerForSlot.GetAll() : default;
			for (int i = 0; depositManagerForSlot != null && i < all.Count; i++)
			{
				if (all[i] != null && all[i].Id == depositId)
				{
					deposit = all[i];
					break;
				}
			}
			string problem = null;
			if (!DepositClaims.Active)
			{
				problem = "no_company_assignment";
			}
			else if (deposit == null)
			{
				problem = "deposit_gone";
			}
			else if (string.IsNullOrEmpty(guid))
			{
				problem = "no_company_assignment";
			}
			else if (!DepositClaims.CanPurchase(depositId, guid))
			{
				problem = "deposit_slots_max";
			}
			double price = problem == null ? DepositClaims.NextPrice(depositId, guid) : 0.0;
			if (problem == null && (company == null || ModEntry.BalanceChecked && !company.HasEnoughMoney(price)))
			{
				problem = "no_money_deposit";
			}
			if (problem != null)
			{
				MpLog.Info($"DEPOSIT-SLOT denied: {problem} (deposit {depositId})");
				if (rejectViaContext)
				{
					MpOpContext.Reject(problem);
				}
				else
				{
					ModEntry.ShowNotification(MpStrings.Reason(problem));
				}
				return;
			}
			MutationJournal.NoteMoney(price, company.Id, 0);
			company.AddMoney(0.0 - price, 0, false);
			// отката у покупки нет: вернуть одни деньги значило бы отдать место даром
			MutationJournal.NoteUncovered("deposit slot; not invertible");
			DepositClaims.RecordPurchase(depositId, guid, price);
			MpLog.Info($"DEPOSIT-SLOT bought: deposit {depositId} company {guid.Substring(0, 8)} price {price:F0}");
			if (ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.IsHost)
			{
				ResearchSync.SendCompanyResearchSync();
			}
			// Хост-локальная покупка (PurchaseDepositSlot host-ветка) идёт мимо конвейера
			// операций: без записи в OpJournal место на месторождении и списание терялись
			// при краш-реплее (E-04). Гостевой DepositSlotIntent журналирует
			// CompleteHostOperation, реплей — не пишется: оба отсекаются Eligible.
			if (!rejectViaContext && HostLocalJournal.Eligible)
			{
				HostLocalJournal.Append(new NetMessage
				{
					Type = MsgType.DepositSlotIntent,
					DepositSlotDepositId = depositId,
					CompanyId = company.Id
				}, "deposit slot");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyDepositSlotFor failed: {ex}");
			MpOpContext.NotePartialApply($"apply_error: deposit slot {ex.Message}");
		}
	}

	private static void SendIntent(NetMessage msg, bool permission, string what)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost || !Permissions.Check(permission, what))
		{
			return;
		}
		try
		{
			net.SendToHost(MpJson.Serialize(msg));
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendIntent failed: {ex.Message}");
		}
	}

	public static void Handle(NetMessage msg)
	{
		switch (msg.Type)
		{
			case MsgType.RouteUnlinkIntent:
				ApplyUnlink(msg);
				break;
			case MsgType.LabResearchIntent:
				ApplyLabResearch(msg);
				break;
			case MsgType.RegionUnlockIntent:
				ApplyRegionUnlock(msg);
				break;
			case MsgType.DepositSlotIntent:
				ApplyDepositSlot(msg);
				break;
			case MsgType.ContractIntent:
				ContractSync.ApplyIntent(msg);
				break;
		}
	}
}
