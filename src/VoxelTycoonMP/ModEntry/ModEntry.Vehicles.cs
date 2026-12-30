using System;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

// Клиентские операции с вагонами: покупка, вкл/выкл, правка состава, чистка зомби.
public partial class ModEntry
{
	private static void CleanupZombieVehicles()
	{
		try
		{
			var vehicles = VehicleSync.AllVehicles();
			for (int i = 0; i < vehicles.Count; i++)
			{
				var candidateVehicle = vehicles[i];
				if (candidateVehicle.Units.Count != 0)
				{
					continue;
				}
				MpLog.Info($"Zombie cleanup: removing empty vehicle {candidateVehicle.Id} (leftover draft in save)");
				try
				{
					if (candidateVehicle.IsAttached)
					{
						candidateVehicle.Detach();
					}
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"ModEntry.CleanupZombieVehicles failed: {ex.Message}");
				}
				try
				{
					candidateVehicle.Remove();
				}
				catch (Exception removeError)
				{
					MpLog.Error($"Zombie cleanup remove failed: {removeError.Message}");
				}
			}
		}
		catch (Exception cleanupError)
		{
			MpLog.Error($"CleanupZombieVehicles failed: {cleanupError.Message}");
		}
	}

	// потолок числа элементов состава из сети: UI игры не порождает гигантских составов,
	// а без потолка неоплатоспособный/враждебный запрос заставлял хост спавнить и
	// выбрасывать десятки тысяч юнитов (SectionCounts клампятся ради того же)
	private const int MaxConsistItems = 64;

	// VT205-25: VehiclePurchaseIntent/VehicleEditIntent нecут имя машины из сети —
	// ограничиваем/чистим до мутаций (сырой многосоткилобайтный payload отвергаем;
	// в реплее усекаем детерминированно, чтобы совпасть с живым применением).
	private static bool ValidateAndCleanVehicleName(NetMessage msg)
	{
		var name = msg?.Vehicle?.Name;
		if (name == null)
		{
			return true;
		}
		if (!NetText.TryCleanName(name, out string clean) && !ReplayingJournal)
		{
			MpLog.Info($"VEHICLE-INTENT-DENIED: vehicle name too long ({name.Length})");
			MpOpContext.Reject("rename_too_long");
			return false;
		}
		msg.Vehicle.Name = clean;
		return true;
	}

	// Тестовый seam (InternalsVisibleTo PatchTest / live fault-injection): вызывается
	// после CreateVehicle + журнальной записи и до остальной части handler-а.
	// Сетевых данных не содержит; в production остаётся null.
	internal static Action AfterVehicleCreated;

	private ApplyResult TryPurchaseVehicleForClient(NetMessage msg, out Vehicle createdVehicle)
	{
		createdVehicle = null;
		try
		{
			if (msg.Vehicle == null || msg.Vehicle.Consist == null || msg.Vehicle.Consist.Length == 0)
			{
				MpLog.Error("VehiclePurchaseIntent: empty consist, ignoring");
				return ApplyResult.Rejected;
			}
			if (msg.Vehicle.Consist.Length > MaxConsistItems)
			{
				MpLog.Error($"VehiclePurchaseIntent: consist too large ({msg.Vehicle.Consist.Length} > {MaxConsistItems}), ignoring");
				return ApplyResult.Rejected;
			}
			if (!ValidateAndCleanVehicleName(msg))
			{
				return ApplyResult.Rejected;
			}
			var depotBuilding = BuildCapture.FindByRef(msg.DepotRef);
			var depot = depotBuilding as VehicleDepot;
			if (depot == null)
			{
				MpLog.Error("VehiclePurchaseIntent: depot not found");
				return ApplyResult.Rejected;
			}
			// рецепты должны обслуживаться этим депо (тип + теги) — игра требует
			// CanServeVehicleRecipe во всех своих путях; без проверки изменённый клиент
			// собирал на хосте машину из чужих для депо рецептов
			if (!DepotCanServeConsist(depot, msg.Vehicle.Consist))
			{
				MpLog.Error("VehiclePurchaseIntent: depot cannot serve requested recipes, ignoring");
				return ApplyResult.Rejected;
			}
			// реплей доверяет журналу: владение депо прошло до краха, а ActorCompany
			// в реплее пуст — EnsureCanModify отверг бы запись
			if (!ReplayingJournal && !OwnershipPolicy.EnsureCanModifyBuilding(MpOpContext.ActorCompany(), depot, "vehicle purchase depot"))
			{
				return ApplyResult.Rejected;
			}
			var buyerCompany = CommandHelpers.CompanyOfActorOrFallback(msg.Vehicle.CompanyId);
			if (buyerCompany == null)
			{
				MpLog.Error("VehiclePurchaseIntent: no actor company resolvable");
				return ApplyResult.Rejected;
			}
			// платёжеспособность и запись леджера — ДО сборки: раньше состав собирался целиком
			// и выбрасывался, а уже проведённая запись с тем же номером после мутации
			// оставляла машину бесплатно
			double requestedPrice = RequestedConsistPrice(msg.Vehicle.Consist);
			if (!PurchaseAllowed(buyerCompany, requestedPrice))
			{
				return ApplyResult.Rejected;
			}
			var purchasedVehicle = createdVehicle = ReplayingJournal
				? VehicleSync.CreateWithId(depot, msg.Vehicle.Id)
				: depot.CreateVehicle();
			// Создание машины теперь имеет инверсию: Failed ниже откатит её
			// полноценным Rollback, а не ручным Remove с Rejected без отката.
			MutationJournal.NoteBuiltVehicle(purchasedVehicle.Id);
			AfterVehicleCreated?.Invoke();
			purchasedVehicle.Company = buyerCompany;
			if (!string.IsNullOrEmpty(msg.Vehicle.Name))
			{
				purchasedVehicle.Name = msg.Vehicle.Name;
			}
			if (!VehicleSync.ApplyConsist(purchasedVehicle, msg.Vehicle.Consist) || purchasedVehicle.Units.Count == 0)
			{
				MpLog.Error("VehiclePurchaseIntent: consist assembly FAILED, rolling back created vehicle");
				// out-параметр обязан обнуляться: иначе вызывающий скопирует расписание
				// на УДАЛЁННУЮ машину — «призрак» с Id=0 попадёт в маршрут и испортит сейв
				createdVehicle = null;
				return ApplyResult.Failed;
			}
			double price = purchasedVehicle.GetPrice(false);
			if (!CommandHelpers.CanAfford(buyerCompany, price))
			{
				MpLog.Error($"VehiclePurchaseIntent: not enough money ({price} > {buyerCompany.Money}), rolling back");
				createdVehicle = null;
				return ApplyResult.Failed;
			}
			// авторство машины: актёр операции; в реплее
			// не перезаписываем — автор уже зафиксирован в мете до краха
			if (!ReplayingJournal)
			{
				AuthorshipRegistry.RecordVehicle(purchasedVehicle.Id, ActorIdentityGuid());
			}
			depot.AddVehicle(purchasedVehicle, false, false);
			VehicleSync.RaiseBoughtEvent(purchasedVehicle);
			if (price != 0.0)
			{
				var actor = MpOpContext.ActorCompany();
				if (actor != null)
				{
					// полный eventId (playerId<<40|opSeq), не голый opSeq: леджер
					// переживает ретраи/реплей без межигроковых коллизий
					long ledgerEventId = ((long)NetSafeActorPlayerId() << 40) | MpOpContext.CurrentOpSeq;
					if (!EconomyRouter.Post(ledgerEventId, actor.Guid,
						EconomyRouter.Category.VehicleBuy, 0.0 - price, $"purchase vehicle {purchasedVehicle.Id}"))
					{
						// дубль eventId — деньги уже списаны первой попыткой той же
						// операции: подавляем списание И запись инверсии целиком (иначе
						// Rollback возвращал бы не списанные деньги), как ChargeHostForRemoteBuild
						MpLog.Info($"LEDGER dup suppressed: purchase charge opseq={ledgerEventId}");
						return ApplyResult.Applied;
					}
				}
				// в журнале инверсий: Failed->Rollback вернёт деньги (раньше покупка
				// оставалась списанной при откаченной мутации)
				MutationJournal.NoteMoney(price, buyerCompany.Id, (byte)BudgetItem.Vehicles);
				buyerCompany.AddMoney(0.0 - price, BudgetItem.Vehicles, false);
			}
			MpLog.Info(
				$"Vehicle purchased for client: id={purchasedVehicle.Id} '{purchasedVehicle.Name}' consist={msg.Vehicle.Consist.Length} "
					+ $"price={price:0.#}");
		}
		catch (Exception ex)
		{
			// stack здесь не логируем: ожидаемая fault-injection ошибка не должна
			// выглядеть в Player.log как незапроцеженный краш-стек оракула
			MpLog.Error($"TryPurchaseVehicleForClient failed: {ex.Message}");
			return ApplyResult.Failed;
		}
		return ApplyResult.Applied;
	}

	// Денежная запись текущей операции («игрок << 40 | номер операции») уже проведена.
	// Списание идёт после мутации, и такая операция повторно не применяется: платёж повторно
	// не прошёл бы, а мутация (машина, заменённый состав) осталась бы бесплатно
	private static bool LedgerEventBooked()
	{
		return EconomyRouter.Contains(((long)NetSafeActorPlayerId() << 40) | MpOpContext.CurrentOpSeq);
	}

	// Проверки до сборки машины: запись леджера этой операции ещё не проведена, и денег хватает.
	// Причина отказа — в логе
	private static bool PurchaseAllowed(Company buyerCompany, double requestedPrice)
	{
		if (LedgerEventBooked())
		{
			MpLog.Error("VehiclePurchaseIntent: ledger event already booked, rejecting before the purchase");
			return false;
		}
		if (!CommandHelpers.CanAfford(buyerCompany, requestedPrice))
		{
			MpLog.Error($"VehiclePurchaseIntent: not enough money ({requestedPrice} > {buyerCompany.Money}), ignoring");
			return false;
		}
		return true;
	}

	// Проверки до замены состава — те же, что при покупке: разница в цене списывается после
	// мутации, и уже проведённая запись с тем же номером оставляла бы замену бесплатной
	private static bool EditAllowed(Company company, double priceDifference)
	{
		if (LedgerEventBooked())
		{
			MpLog.Error("VehicleEditIntent: ledger event already booked, rejecting before the edit");
			return false;
		}
		if (!CommandHelpers.CanAfford(company, priceDifference))
		{
			MpLog.Error(
				$"VehicleEditIntent: not enough money ({priceDifference} needed, "
					+ $"{(company != null ? company.Money.ToString() : "?")} available)");
			return false;
		}
		return true;
	}

	// личность актора текущей операции (авторство машин): по playerId из реестра,
	// фолбэк — своя (хост/локальная покупка)
	private static string ActorIdentityGuid()
	{
		return OwnershipPolicy.ActorIdentityOfCurrentOp();
	}

	private static ApplyResult TrySetVehicleEnabledForClient(NetMessage msg)
	{
		try
		{
			var vehicle = VehicleSync.FindByIdSafe(msg.VehicleId);
			if (vehicle == null)
			{
				return ApplyResult.Rejected;
			}
			if (msg.VehicleOrder != VehicleOrder.None)
			{
				var refusal = ApplyVehicleOrder(vehicle, msg);
				if (refusal != null)
				{
					MpOpContext.Reject(refusal);
					return ApplyResult.Rejected;
				}
			}
			else if (vehicle.IsEnabled != msg.VehicleEnabled)
			{
				// Applying вокруг сеттера: его Postfix сам бродкастит на хосте —
				// без флага каждый тоггл клиента уходил всем ДВАЖДЫ
				bool prevApplying = VehicleExtensions_SetIsEnabled_Patch.Applying;
				VehicleExtensions_SetIsEnabled_Patch.Applying = true;
				try
				{
					// Сеттер свойства игры пишет _isEnabled ДО OnIsEnabledChanged — исключение
					// в событии оставляет мир полуприменённым, инверсии у мутации нет:
					// помечаем ДО мутации, иначе Failed->Rollback вернул бы вакуумный
					// true «ничего не изменилось» и молча выбросил изменённый мир.
					// В обновлении игры SetIsEnabled(value, playUiHorn) всегда играет гудок
					// при включении; сетевому применению нужен только property-setter.
					MutationJournal.NoteUncovered("vehicle set-enabled; not invertible");
					vehicle.IsEnabled = msg.VehicleEnabled;
				}
				finally
				{
					VehicleExtensions_SetIsEnabled_Patch.Applying = prevApplying;
				}
			}
			var net = Net;
			// убранной машины уже нет — о ней сказало сообщение об удалении
			if (net != null && net.IsActive && net.HasAudience() && msg.VehicleOrder != VehicleOrder.RemoveWreck)
			{
				var intent = new NetMessage
				{
					Type = MsgType.VehicleSetEnabledIntent,
					VehicleId = msg.VehicleId,
					VehicleEnabled = vehicle.IsEnabled
				};
				MpOpContext.Tag(intent);
				net.Broadcast(MpJson.Serialize(intent));
			}
			return ApplyResult.Applied;
		}
		catch (Exception ex)
		{
			MpLog.Error($"TrySetVehicleEnabledForClient failed: {ex}");
			// как покупка/правка состава: исключение могло упасть уже ПОСЛЕ мутации
			// поля — Failed, а не Rejected. Хендлер при не-Applied зовёт Reject, но
			// PartialApply бьёт RejectedThisOp в ResolveResult => конвейер пойдёт в
			// Rollback, а при непокрытии (NoteUncovered выше) — в MpTaint; Rejected же
			// молча выбрасывал op-буфер с ретрансляцией, не откатывая изменённый мир
			MpOpContext.NotePartialApply("vehicle_enable_failed");
			return ApplyResult.Failed;
		}
	}

	// приказ может и включить машину; рассылка об этом — одна, из TrySetVehicleEnabledForClient
	private static string ApplyVehicleOrder(Vehicle vehicle, NetMessage msg)
	{
		bool prevApplying = VehicleExtensions_SetIsEnabled_Patch.Applying;
		VehicleExtensions_SetIsEnabled_Patch.Applying = true;
		try
		{
			return VehicleOrders.Apply(vehicle, msg);
		}
		finally
		{
			VehicleExtensions_SetIsEnabled_Patch.Applying = prevApplying;
		}
	}

	private static void ApplyVehicleEnabled(NetMessage msg)
	{
		try
		{
			var vehicle = VehicleSync.FindByIdSafe(msg.VehicleId);
			if (vehicle == null)
			{
				MpOpContext.DeferApply($"vehicle {msg.VehicleId} not created yet");
			}
			else if (vehicle.IsEnabled != msg.VehicleEnabled)
			{
				vehicle.IsEnabled = msg.VehicleEnabled;
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyVehicleEnabled failed: {ex.Message}");
			MpOpContext.RejectApply($"apply_error: {ex.Message}");
		}
	}

	// Хост: правка состава машины в депо по просьбе клиента. Состав сначала собирается на
	// черновой машине и только потом переносится на настоящую; разница в цене списывается/возвращается.
	private ApplyResult TryEditVehicleForClient(NetMessage msg)
	{
		try
		{
			if (msg.Vehicle == null || msg.Vehicle.Consist == null || msg.Vehicle.Consist.Length == 0)
			{
				MpLog.Error("VehicleEditIntent: empty consist, ignoring");
				return ApplyResult.Rejected;
			}
			if (msg.Vehicle.Consist.Length > MaxConsistItems)
			{
				MpLog.Error($"VehicleEditIntent: consist too large ({msg.Vehicle.Consist.Length} > {MaxConsistItems}), ignoring");
				return ApplyResult.Rejected;
			}
			if (!ValidateAndCleanVehicleName(msg))
			{
				return ApplyResult.Rejected;
			}
			var unit = LazyManager<TrackUnitManager>.Current.FindById(msg.Vehicle.Id);
			var originalVehicle = unit as Vehicle;
			if (originalVehicle != null && RenameSync.IsVehicleRename(originalVehicle, msg.Vehicle))
			{
				return RenameVehicleForClient(originalVehicle, msg.Vehicle.Name);
			}
			if (originalVehicle == null || originalVehicle.Depot == null)
			{
				MpLog.Error("VehicleEditIntent: vehicle not found or not in depot, ignoring");
				return ApplyResult.Rejected;
			}
			// реплей доверяет журналу (актора в реестре нет — EnsureCanModifyUnit
			// отверг бы уже проведённую до краха правку)
			if (!ReplayingJournal && !OwnershipPolicy.EnsureCanModifyUnit(MpOpContext.ActorCompany(), originalVehicle, "vehicle edit"))
			{
				return ApplyResult.Rejected;
			}
			for (int i = 0; i < msg.Vehicle.Consist.Length; i++)
			{
				if (!LazyManager<VehicleRecipeManager>.Current.TryGet(msg.Vehicle.Consist[i].RecipeId, out _))
				{
					MpLog.Error($"VehicleEditIntent: unknown recipe {msg.Vehicle.Consist[i].RecipeId}, ignoring edit");
					return ApplyResult.Rejected;
				}
			}
			// как при покупке: рецепты состава должны обслуживаться депо (тип + теги)
			// — игра требует CanServeVehicleRecipe во всех своих путях правки
			if (!DepotCanServeConsist(originalVehicle.Depot, msg.Vehicle.Consist))
			{
				MpLog.Error("VehicleEditIntent: depot cannot serve requested recipes, ignoring edit");
				return ApplyResult.Rejected;
			}
			double oldConsistPrice = 0.0;
			try
			{
				oldConsistPrice = originalVehicle.Consist.GetPrice(true);
			}
			catch (Exception ex)
			{
				MpLog.Error($"VehicleEditIntent: GetPrice failed: {ex.Message}");
				return ApplyResult.Rejected;
			}
			double requestedConsistPrice = RequestedConsistPrice(msg.Vehicle.Consist);
			if (!EditAllowed(originalVehicle.Company, requestedConsistPrice - oldConsistPrice))
			{
				return ApplyResult.Rejected;
			}
			if (!ReshapeViaDraft(originalVehicle, msg.Vehicle.Consist))
			{
				return ApplyResult.Rejected;
			}
			// ReshapeViaDraft уже проверил Units.Count > 0 у черновика до
			// CopyConsistFrom на оригинал; здесь больше нет Remove→Rejected.
			// состав оригинала уже заменён — мутация без инверсии в журнале: без этой
			// пометки сбой в хвосте ниже (событие Edited/деньги) «откатывался» вакуумно
			// (Rollback по журналу без записи возвращал true) и оставлял мир изменённым
			// молча; NoteUncovered => Rollback честно вернёт false => MpTaint
			MutationJournal.NoteUncovered("consist replaced; not invertible");
			if (!string.IsNullOrEmpty(msg.Vehicle.Name))
			{
				originalVehicle.Name = msg.Vehicle.Name;
			}
			VehicleSync.RaiseEditedEvent(originalVehicle);
			ChargeConsistPriceDifference(originalVehicle, oldConsistPrice);
			MpOpContext.NoteTouched($"C:{originalVehicle.Id}");
			MpOpContext.NoteTouched($"S:{originalVehicle.Id}");
			MpLog.Info(
				$"Vehicle edited for client: id={originalVehicle.Id} new consist={msg.Vehicle.Consist.Length} "
					+ $"units={originalVehicle.Units.Count}");
		}
		catch (Exception editError)
		{
			MpLog.Error($"TryEditVehicleForClient failed: {editError}");
			// как покупка: исключение могло упасть уже ПОСЛЕ мутаций — Failed, чтобы
			// конвейер (Failed->NotePartialApply->Rollback/при непокрытии MpTaint)
			// не выбросил изменённый мир молча, как Rejected
			return ApplyResult.Failed;
		}
		return ApplyResult.Applied;
	}

	private static ApplyResult RenameVehicleForClient(Vehicle vehicle, string name)
	{
		if (!ReplayingJournal && !OwnershipPolicy.EnsureCanModifyUnit(MpOpContext.ActorCompany(), vehicle, "vehicle rename"))
		{
			return ApplyResult.Rejected;
		}
		MutationJournal.NoteUncovered("vehicle rename; not invertible");
		vehicle.Name = name;
		MpOpContext.NoteTouched($"C:{vehicle.Id}");
		VehicleSync.SendLifecycleAdded(vehicle);
		return ApplyResult.Applied;
	}

	// Цена запрошенного состава по рецептам (для проверки «хватит ли денег» до мутаций).
	// Неизвестный рецепт не имеет цены — возвращает +∞, чтобы оценка оставалась верхней
	// границей. При сбое расчёта возвращает то, что успело накопиться.
	private static double RequestedConsistPrice(VehicleConsistItemDto[] consist)
	{
		double requestedConsistPrice = 0.0;
		try
		{
			VehicleRecipe requestedRecipe = null;
			for (int i = 0; i < consist.Length; i++)
			{
				if (!LazyManager<VehicleRecipeManager>.Current.TryGet(consist[i].RecipeId, out requestedRecipe))
				{
					// пропуски занижали сумму, и предпроверка денег переставала быть
					// верхней границей: неоплатоспособный состав прошёл бы до сборки.
					// Вызыватели сегодня отбраковывают неизвестные рецепты заранее —
					// это страховка для новых вызывов (CanAfford отвергнет +∞)
					MpLog.Dbg($"ModEntry.RequestedConsistPrice: unknown recipe {consist[i].RecipeId}, treating as infinitely expensive");
					return double.PositiveInfinity;
				}
				var sections = requestedRecipe.Sections;
				if (sections == null || sections.Length == 0)
				{
					requestedConsistPrice += requestedRecipe.Price;
					continue;
				}
				for (int j = 0; j < sections.Length; j++)
				{
					int sectionCount = sections[j].Count;
					if (consist[i].SectionCounts != null && j < consist[i].SectionCounts.Length)
					{
						sectionCount = consist[i].SectionCounts[j];
					}
					sectionCount = Mathf.Clamp(sectionCount, sections[j].MinCount, sections[j].MaxCount);
					var units = sections[j].Units;
					if (units != null && units.Length != 0)
					{
						for (int k = 0; k < units.Length; k++)
						{
							requestedConsistPrice += sectionCount * units[k].Unit.SharedData.Price;
						}
					}
				}
			}
		}
		catch (Exception recipeError)
		{
			MpLog.Dbg($"ModEntry.RequestedConsistPrice failed: {recipeError.Message}");
		}
		return requestedConsistPrice;
	}

	// Депо обслуживает все рецепты состава? Игра требует это (CanServeVehicleRecipe:
	// тип машины + пересечение тегов) в CopyVehicleTool/VehicleUnitPickerWindow/
	// VehicleMaintenanceManager — состав из чужих для депо рецептов ломает состояние.
	private static bool DepotCanServeConsist(VehicleDepot depot, VehicleConsistItemDto[] consist)
	{
		if (depot == null)
		{
			return false;
		}
		for (int i = 0; i < consist.Length; i++)
		{
			if (!LazyManager<VehicleRecipeManager>.Current.TryGet(consist[i].RecipeId, out VehicleRecipe recipe)
				|| !depot.CanServeVehicleRecipe(recipe))
			{
				return false;
			}
		}
		return true;
	}

	// Новый состав собирается на черновой машине в том же депо; получилось — переносится на
	// настоящую. false = правка не удалась (если настоящая уже была затронута — отмечается
	// частичное применение).
	private static bool ReshapeViaDraft(Vehicle originalVehicle, VehicleConsistItemDto[] requestedConsist)
	{
		try
		{
			var draftVehicle = originalVehicle.Depot.CreateVehicle();
			try
			{
				draftVehicle.Name = originalVehicle.Name;
				draftVehicle.CopyConsistFrom(originalVehicle.Consist, (VehicleUnit.CloneOptions)7, false);
				if (!VehicleSync.ReshapeConsist(draftVehicle, requestedConsist) || draftVehicle.Units.Count == 0)
				{
					// черновик снимает единственный Remove в finally: второй Remove здесь
					// бросал ArgumentException из VehicleManager.Unregister, подменял
					// return false внешним catch (NoteUncovered+PartialApply) и поднимал
					// ложный MpTaint на безобидном отказе правки состава
					MpLog.Error("VehicleEditIntent: draft reshape failed, aborting (original intact)");
					return false;
				}
				originalVehicle.CopyConsistFrom(draftVehicle.Consist, (VehicleUnit.CloneOptions)7, true);
			}
			finally
			{
				draftVehicle.Remove();
			}
			return true;
		}
		catch (Exception copyError)
		{
			MpLog.Error($"VehicleEditIntent: CopyConsistFrom failed: {copyError.Message}");
			MutationJournal.NoteUncovered("consist edit after replace:true");
			MpOpContext.NotePartialApply("consist_edit_failed");
			return false;
		}
	}

	private static void ChargeConsistPriceDifference(Vehicle vehicle, double oldConsistPrice)
	{
		var company = vehicle.Company;
		if (company == null)
		{
			return;
		}
		// обе цены — «фактические»: CloneOptions.Stats переносит RunningTime, поэтому
		// оставшиеся вагоны оцениваются здесь так же, как в oldConsistPrice, и их износ
		// не списывается повторно (семантика ванильного EditVehicleWindow: добавленные
		// по базе, удалённые по фактической). Базовая GetPrice(false) списывала до 50%
		// базовой цены каждого оставшегося вагона на каждой правке наезжавшей машины
		double priceDifference = vehicle.GetPrice(true) - oldConsistPrice;
		if (priceDifference != 0.0)
		{
			// леджер с полным eventId + журнал инверсий: раньше правка состава
			// была единственной денежной операцией без дедупа и отката
			var actor = MpOpContext.ActorCompany();
			if (actor != null)
			{
				long ledgerEventId = ((long)NetSafeActorPlayerId() << 40) | MpOpContext.CurrentOpSeq;
				if (!EconomyRouter.Post(ledgerEventId, actor.Guid,
					EconomyRouter.Category.VehicleBuy, 0.0 - priceDifference, $"edit vehicle {vehicle.Id}"))
				{
					// дубль eventId — разница уже списана первой попыткой той же правки:
					// подавляем и списание, и запись инверсии (иначе Rollback возвращал бы
					// не списанные деньги), как ChargeHostForRemoteBuild у стройки
					MpLog.Info($"LEDGER dup suppressed: consist edit charge opseq={ledgerEventId}");
					return;
				}
			}
			MutationJournal.NoteMoney(priceDifference, company.Id, (byte)BudgetItem.Vehicles);
			company.AddMoney(0.0 - priceDifference, BudgetItem.Vehicles, false);
		}
	}
}
