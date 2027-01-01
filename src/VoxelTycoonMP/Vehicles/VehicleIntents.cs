using System;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Serialization;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

// Запросы гостей по машинам: буксировка в депо и переоснащение вагона.
public static class VehicleIntents
{
	// Отказ до списания и мутаций. Игра бросает в AddVehicle для машины, не стоящей на
	// путях, и для депо не её типа; отказ после списания оборачивался откатом, а для машины,
	// уже лежащей в депо, — тайнтом всей сессии, хотя мир не был тронут
	private static string TowPreflightRefusal(Vehicle vehicle, VehicleDepot depot)
	{
		if (!vehicle.IsAttached || vehicle.Type != depot.VehicleType)
		{
			return "tow_invalid";
		}
		return null;
	}

	internal static void HandleVehicleTowIntent(NetMessage msg, int requesterPeerKey)
	{
		double chargedTowPrice = 0.0;
		Company chargedCompany = null;
		try
		{
			if (msg.VehicleId == 0 || msg.DepotRef == null)
			{
				MpOpContext.Reject("tow_invalid");
				return;
			}
			if (!ModEntry.ReplayingJournal && !Permissions.Vehicles)
			{
				MpOpContext.Reject("no_rights_vehicles");
				return;
			}
			var vehicle = TowIntentSteps.FindVehicle(msg.VehicleId);
			if (vehicle == null)
			{
				MpLog.Info($"TOW-DENIED: vehicle {msg.VehicleId} not found");
				MpOpContext.Reject("tow_vehicle_not_found");
				return;
			}
			var depotBuilding = BuildCapture.FindByRef(msg.DepotRef);
			var depot = depotBuilding as VehicleDepot;
			if (depot == null)
			{
				MpLog.Info("TOW-DENIED: depot not found");
				MpOpContext.Reject("tow_depot_not_found");
				return;
			}
			// сверка компании — в coop она тривиальна (компания одна), поэтому гард IsSeparate стоял
			// здесь только чтобы не отвергать буксировку в общем режиме. Но условие
			// actorCompanyRecord != null пропускало отсоединённого актора: тот буксировал
			// чужую машину и списывал деньги с её компании. Требуемо и сверка компании, и
			// личный режим авторства (CanModify проверяет PersonalAuthorshipOnly первым).
			var towRefusal = TowPreflightRefusal(vehicle, depot);
			if (towRefusal != null)
			{
				MpLog.Info($"TOW-DENIED: {towRefusal} (vehicle {msg.VehicleId})");
				MpOpContext.Reject(towRefusal);
				return;
			}
			var actorCompanyRecord = MpOpContext.ActorCompany();
			// машина — на тех же условиях, что депо: личный режим авторства проверяется и для
			// неё (без этого гость буксировал чужой состав в своё депо)
			var towTargetOwned = OwnershipPolicy.CanModify(actorCompanyRecord, depot)
				&& OwnershipPolicy.CanModify(actorCompanyRecord, vehicle)
				&& (actorCompanyRecord == null || vehicle.Company == null
					|| vehicle.Company.Id == actorCompanyRecord.CompanyId);
			if (!towTargetOwned)
			{
				MpLog.Info($"TOW-DENIED: foreign vehicle/depot (actor={(actorCompanyRecord == null ? "none" : actorCompanyRecord.Guid)})");
				MpOpContext.Reject(OwnershipPolicy.DenyReasonForGroup());
				return;
			}
			double towPrice = VehicleDepotHelper.GetTowPrice(vehicle, depot);
			if (vehicle.Company != null && ModEntry.BalanceChecked && !vehicle.Company.HasEnoughMoney(towPrice))
			{
				MpLog.Info($"TOW-DENIED: not enough money {towPrice:F0}");
				MpOpContext.Reject("not_enough_money");
				return;
			}
			// дедуп до мутаций (эталон TrackSync/TerrainSync): результат Post
			// раньше игнорировался, и повторная доставка применяла и буксировку,
			// и списание дважды. Запись обязательна и при null-акторе (ушедший пир):
			// coop-дефолт пропускает его до списания — без записи повторная доставка
			// того же opSeq списала бы цену дважды. Списываем компанию машины, её guid
			// и пишем (ByGameId?.Guid, как у city fund): guid — лишь метка леджера,
			// дедуп идёт по eventId (playerId<<40|opSeq), он стабилен и без актора
			var ledgerCompanyGuid = vehicle.Company != null
				? CompanyRegistry.ByGameId(vehicle.Company.Id)?.Guid
				: actorCompanyRecord?.Guid;
			if (!EconomyRouter.Post(((long)ModEntry.NetSafeActorPlayerId() << 40) | MpOpContext.CurrentOpSeq, ledgerCompanyGuid,
				EconomyRouter.Category.VehicleBuy, 0.0 - towPrice, $"tow:{msg.VehicleId}"))
			{
				MpLog.Info($"LEDGER dup suppressed: tow charge vehicle={msg.VehicleId}");
				return;
			}
			if (vehicle.Company != null)
			{
				chargedCompany = vehicle.Company;
				// в журнале инверсий с правильной статьёй: конвейерный Rollback
				// вернёт буксировку даже если локальный refund в catch не успел
				MutationJournal.NoteMoney(towPrice, chargedCompany.Id, (byte)BudgetItem.Vehicles);
				chargedCompany.AddMoney(0.0 - towPrice, BudgetItem.Vehicles, true);
				chargedTowPrice = towPrice;
			}
			// буксируемое состояние машины (отцепление/деактивация) инверсии не имеет:
			// помечаем ДО мутаций, иначе Failed->Rollback вернул бы вакуумный true
			// «ничего не изменилось» и молча выбросил недоехавшую машину (тот же
			// паттерн, что TrySetVehicleEnabledForClient у set-enabled)
			MutationJournal.NoteUncovered("vehicle tow; state not invertible");
			vehicle.PrepareForDepot();
			depot.AddVehicle(vehicle, false, false);
			MpLog.Info($"TOW: vehicle {msg.VehicleId} towed to depot, price={towPrice:F0}");
		}
		catch (Exception ex)
		{
			// локальный возврат — только там, где конвейерный откат денег не вернёт
			// (краш-реплей: журнал мутаций не открыт, NoteMoney не зарегистрирована;
			// либо журнал помечен неполным NoteUncovered выше): на живом хосте их
			// вернёт Rollback по журнальной записи — иначе двойной возврат
			if (!MutationJournal.Usable)
			{
				TowIntentSteps.RefundFailedCharge(chargedCompany, chargedTowPrice);
			}
			// Fail (не Reject): исключение могло упасть уже ПОСЛЕ мутаций — Failed
			// запускает Rollback, а при непокрытии (NoteUncovered) — MpTaint; Reject
			// не откатывал ничего и молча оставлял изменённый мир без записи в OpJournal
			MpOpContext.Fail("apply_error", "HandleVehicleTowIntent", ex);
		}
	}

	// MsgType.VehicleUnitStorageIntent: переоснащение вагона из окна машины — применяет
	// только хост, клиент получает результат снимком ProductionSync (волна ~2,5 с).
	internal static void HandleVehicleUnitStorageIntent(NetMessage msg, int requesterPeerKey)
	{
		try
		{
			var vehicle = LazyManager<TrackUnitManager>.Current.FindById(msg.VehicleId) as Vehicle;
			if (vehicle == null || msg.UnitIndex < 0 || msg.UnitIndex >= vehicle.Units.Count)
			{
				MpOpContext.Reject("vehicle_not_found");
				return;
			}
			var unit = vehicle.Units[msg.UnitIndex];
			if (ModEntry.HostApplySide && !ModEntry.ReplayingJournal
				&& !OwnershipPolicy.EnsureCanModifyUnit(MpOpContext.ActorCompany(), vehicle, "vehicle unit storage"))
			{
				MpOpContext.Reject(OwnershipPolicy.DenyReason(MpOpContext.ActorCompany(), vehicle));
				return;
			}
			Storage storage = null;
			if (msg.CargoItemId != 0)
			{
				var cargoItem = CommandHelpers.FindItemById(msg.CargoItemId);
				if (cargoItem == null)
				{
					MpOpContext.Reject("storage_item_unknown");
					return;
				}
				if (!LazyManager<StorageManager>.Current.TryGetStorage(unit.AssetId, cargoItem, out storage))
				{
					MpOpContext.Reject("storage_item_not_available");
					return;
				}
			}
			MutationJournal.NoteUncovered("vehicle unit storage; not invertible");
			StorageHelper_Set_Patch.Applying = true;
			try
			{
				StorageHelper.Set(unit, msg.CargoItemId == 0 && msg.Refitable, storage);
			}
			finally
			{
				StorageHelper_Set_Patch.Applying = false;
			}
		}
		catch (Exception ex)
		{
			MpOpContext.Fail("apply_error", "HandleVehicleUnitStorageIntent", ex);
		}
	}
}
