using System;
using System.Collections;
using System.Reflection;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Cities;
using VoxelTycoon.Recipes;
using VoxelTycoon.Researches;
using VoxelTycoon.Serialization;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Интенты устройств/экономики: фильтры, рецепты, склады, шахты, кредиты, город, HQ, замена вагонов, эвакуатор.
public partial class ModEntry
{
	private static float _nextIntentBlockedNotifyAt;

	public static ClientIntentDecision DecideClientIntent()
	{
		var net = Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			return ClientIntentDecision.RunOriginal;
		}
		if (SaveManager.LoadingMetadata != null)
		{
			return ClientIntentDecision.RunOriginal;
		}
		if (ProductionSync.ApplyingDeviceState)
		{
			return ClientIntentDecision.RunOriginal;
		}
		if (!SessionController.CanSubmitCommands)
		{
			return ClientIntentDecision.Block;
		}
		return ClientIntentDecision.SendIntent;
	}

	public static void NotifyIntentBlocked()
	{
		if (Time.unscaledTime >= _nextIntentBlockedNotifyAt)
		{
			_nextIntentBlockedNotifyAt = Time.unscaledTime + 5f;
			ShowNotification(MpStrings.Get("mp_wait_ready"));
		}
	}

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

	private static void HandleVehicleTowIntent(NetMessage msg, int requesterPeerKey)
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
			if (!ReplayingJournal && !Permissions.Vehicles)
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
			if (vehicle.Company != null && BalanceChecked && !vehicle.Company.HasEnoughMoney(towPrice))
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
			if (!EconomyRouter.Post(((long)NetSafeActorPlayerId() << 40) | MpOpContext.CurrentOpSeq, ledgerCompanyGuid,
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

	private static void HandleDeviceSwapIntent(NetMessage msg, int requesterPeerKey)
	{
		try
		{
			var building = ResolveBuildingRefMsg(msg);
			var device = building as Device;
			if (device == null)
			{
				MpOpContext.Reject("device_not_found");
				return;
			}
			if (!ReplayingJournal && !Permissions.Buildings)
			{
				MpOpContext.Reject("no_rights_buildings");
				return;
			}
			if (!DeviceIntentOwnershipOk(device))
			{
				MpOpContext.Reject(OwnershipPolicy.DenyReason(MpOpContext.ActorCompany(), device));
				return;
			}
			var signalConnection = ResolveDeviceConnection(device, msg.SignalConnection);
			var cargoConnection = ResolveDeviceConnection(device, msg.CargoConnection);
			if (signalConnection == null || cargoConnection == null)
			{
				MpLog.Info("DEVICE-SWAP-DENIED: connection not found or not on this device");
				MpOpContext.Reject("device_connection_not_found");
			}
			else if (signalConnection.IsStart != cargoConnection.IsStart)
			{
				MpLog.Info("DEVICE-SWAP-DENIED: input <-> output pair");
				MpOpContext.Reject("device_swap_mismatch");
			}
			else
			{
				// VT205-10: обмен соединений необратим; сбой после него обязан дать
				// Rollback=false → MpTaint, а не «откат» пустого журнала.
				MutationJournal.NoteUncovered("device swap connections; not invertible");
				device.SwapConnections(signalConnection, cargoConnection);
				Production?.BroadcastDeviceNow(device);
			}
		}
		catch (Exception ex)
		{
			// VT205-10: исключение могло упасть уже ПОСЛЕ мутации — Failed (Rollback/taint),
			// а не Rejected, который бросал изменённый мир без отката и без записи.
			MpOpContext.Fail("apply_error", "HandleDeviceSwapIntent", ex);
		}
	}

	private static TrackConnection ResolveDeviceConnection(Device device, TrackRefDto connectionRef)
	{
		try
		{
			if (connectionRef == null || device == null)
			{
				return null;
			}
			var building = BuildCapture.FindByRef(new BuildingRefDto
			{
				AssetId = connectionRef.AssetId,
				X = connectionRef.X,
				Y = connectionRef.Y,
				Z = connectionRef.Z,
				Rotation = connectionRef.Rotation
			});
			var track = building as Track;
			if (track == null)
			{
				return null;
			}
			var connection = track.GetConnection(connectionRef.ConnectionIndex);
			if (connection == null)
			{
				return null;
			}
			var spawnConnections = device.SpawnConnections;
			if (spawnConnections == null)
			{
				return null;
			}
			for (int i = 0; i < spawnConnections.Length; i++)
			{
				if (spawnConnections[i] == connection)
				{
					return connection;
				}
			}
			return null;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModEntry.ResolveDeviceConnection", swallowed);
			return null;
		}
	}

	private static void HandleFilterIntent(NetMessage msg, int requesterPeerKey)
	{
		try
		{
			var building = ResolveBuildingRefMsg(msg);
			if (building == null)
			{
				MpOpContext.Reject("device_not_found");
				return;
			}
			if (!ReplayingJournal && !Permissions.Buildings)
			{
				MpOpContext.Reject("no_rights_buildings");
				return;
			}
			if (!DeviceIntentOwnershipOk(building))
			{
				MpOpContext.Reject(OwnershipPolicy.DenyReason(MpOpContext.ActorCompany(), building));
				return;
			}
			Item filterItem = null;
			if (msg.CargoItemId != 0)
			{
				filterItem = FindItemById(msg.CargoItemId);
				if (filterItem == null)
				{
					MpLog.Info($"FILTER-DENIED: unknown item {msg.CargoItemId}");
					MpOpContext.Reject("unknown_item");
					return;
				}
			}
			if (msg.SaveFreshCopy)
			{
				var connector = building as ConveyorConnector;
				if (connector != null)
				{
					MutationJournal.NoteUncovered("connector filter; not invertible");
					connector.Filter = filterItem;
					Production?.BroadcastBuildingNow(connector);
					return;
				}
			}
			if (!msg.SaveFreshCopy)
			{
				var filter = building as ConveyorFilter;
				if (filter != null)
				{
					MutationJournal.NoteUncovered("conveyor filter; not invertible");
					filter.Filter = filterItem;
					Production?.BroadcastBuildingNow(filter);
					return;
				}
			}
			// тип здания не соответствует дискриминатору SaveFreshCopy (коннектор/фильтр):
			// тихий провал резолвился APPLIED — ack OK на неприменённый фильтр
			MpOpContext.Reject("device_not_found");
		}
		catch (Exception ex)
		{
			// VT205-10: мутация сеттера уже могла произойти — Failed, а не Rejected.
			MpOpContext.Fail("apply_error", "HandleFilterIntent", ex);
		}
	}

	private static void HandleStorageItemIntent(NetMessage msg, int requesterPeerKey)
	{
		try
		{
			var building = ResolveBuildingRefMsg(msg);
			var storageBuilding = building as StorageNetworkBuilding;
			if (storageBuilding == null)
			{
				if (HostApplySide)
				{
					MpOpContext.Reject("device_not_found");
				}
				return;
			}
			// права — на живом хосте; реплею журналу доверяем
			// (Net==null в реплее валил хендлер NRE — storage-item не восстанавливался)
			if (HostApplySide && !ReplayingJournal)
			{
				if (!Permissions.Buildings)
				{
					MpOpContext.Reject("no_rights_buildings");
					return;
				}
				if (!DeviceIntentOwnershipOk(storageBuilding))
				{
					MpOpContext.Reject(OwnershipPolicy.DenyReason(MpOpContext.ActorCompany(), storageBuilding));
					return;
				}
			}
			Storage storage = null;
			if (msg.CargoItemId != 0)
			{
				Item cargoItem = null;
				cargoItem = FindItemById(msg.CargoItemId);
				if (cargoItem == null)
				{
					if (HostApplySide)
					{
						MpOpContext.Reject("storage_item_unknown");
					}
					return;
				}
				if (!LazyManager<StorageManager>.Current.TryGetStorage(storageBuilding.AssetId, cargoItem, out storage))
				{
					if (HostApplySide)
					{
						MpOpContext.Reject("storage_item_not_available");
					}
					return;
				}
			}
			// VT205-10: содержимое склада не имеет инверсии; любой сбой после Set —
			// Failed с непокрытым журналом → MpTaint, а не Rejected без отката.
			MutationJournal.NoteUncovered("storage item; not invertible");
			StorageHelper_Set_Patch.Applying = true;
			try
			{
				StorageHelper.Set(storageBuilding, msg.CargoItemId == 0 && msg.Refitable, storage);
			}
			finally
			{
				StorageHelper_Set_Patch.Applying = false;
			}
			if (Net != null && Net.IsActive && Net.IsHost && Net.HasAudience())
			{
				Net.Broadcast(MpJson.Serialize(msg));
			}
		}
		catch (Exception ex)
		{
			MpOpContext.Fail("apply_error", "HandleStorageItemIntent", ex);
		}
	}

	// MsgType.VehicleUnitStorageIntent: переоснащение вагона из окна машины — применяет
	// только хост, клиент получает результат снимком ProductionSync (волна ~2,5 с).
	private static void HandleVehicleUnitStorageIntent(NetMessage msg, int requesterPeerKey)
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
			if (HostApplySide && !ReplayingJournal
				&& !OwnershipPolicy.EnsureCanModifyUnit(MpOpContext.ActorCompany(), vehicle, "vehicle unit storage"))
			{
				MpOpContext.Reject(OwnershipPolicy.DenyReason(MpOpContext.ActorCompany(), vehicle));
				return;
			}
			Storage storage = null;
			if (msg.CargoItemId != 0)
			{
				var cargoItem = FindItemById(msg.CargoItemId);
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

	private static void HandleMineEnabledIntent(NetMessage msg, int requesterPeerKey)
	{
		try
		{
			var building = ResolveBuildingRefMsg(msg);
			var mine = building as Mine;
			if (mine == null)
			{
				// Lab объявляет собственный IsEnabled (не Device) и едет тем же типом
				// сообщения — тот же класс операции (тумблер здания)
				var lab = building as Lab;
				if (lab == null)
				{
					MpOpContext.Reject("device_not_found");
					return;
				}
				if (!ReplayingJournal && !Permissions.Buildings)
				{
					MpOpContext.Reject("no_rights_buildings");
					return;
				}
				if (!DeviceIntentOwnershipOk(lab))
				{
					MpOpContext.Reject(OwnershipPolicy.DenyReason(MpOpContext.ActorCompany(), lab));
					return;
				}
				MutationJournal.NoteUncovered("lab enabled; not invertible");
				lab.IsEnabled = msg.VehicleEnabled;
				// BroadcastBuildingNow для не-Mine/Device уходит в ForceFullSnapshot
				// (чистит кэши дельт всего производства): тумблер доедет регулярной
				// дельтой CollectMineLab — её дедуп сравнивает IsEnabled
				return;
			}
			if (!ReplayingJournal && !Permissions.Buildings)
			{
				MpOpContext.Reject("no_rights_buildings");
				return;
			}
			if (!DeviceIntentOwnershipOk(mine))
			{
				MpOpContext.Reject(OwnershipPolicy.DenyReason(MpOpContext.ActorCompany(), mine));
				return;
			}
			MutationJournal.NoteUncovered("mine enabled; not invertible");
			mine.IsEnabled = msg.VehicleEnabled;
			Production?.BroadcastBuildingNow(mine);
		}
		catch (Exception ex)
		{
			MpOpContext.Fail("apply_error", "HandleMineEnabledIntent", ex);
		}
	}

	private static bool DeviceIntentOwnershipOk(Building building)
	{
		try
		{
			// единая точка владения — OwnCompanyOnly и PersonalAuthorshipOnly
			// раньше не действовали на устройства/фильтры/шахты/склады/эвакуатор
			// (своя проверка только company== в separate)
			return OwnershipPolicy.CanModify(MpOpContext.ActorCompany(), building);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModEntry.DeviceIntentOwnershipOk", swallowed);
			return false;
		}
	}

	public static void SendDeviceRecipeIntent(Device device, Recipe recipe)
	{
		try
		{
			if (device != null && Net != null && Net.IsActive && !Net.IsHost)
			{
				var deviceRef = BuildCapture.RefOf(device);
				Net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.DeviceRecipeIntent,
					AssetId = deviceRef.AssetId,
					X = deviceRef.X,
					Y = deviceRef.Y,
					Z = deviceRef.Z,
					Rotation = deviceRef.Rotation,
					ResearchId = recipe?.AssetId ?? 0
				}));
				MpLog.Info(
					$"DEVICE recipe intent: {deviceRef.X},{deviceRef.Z} -> {(recipe != null ? recipe.AssetId.ToString() : "<clear>")}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendDeviceRecipeIntent failed: {ex.Message}");
		}
	}

	public static void SendDeviceEnabledIntent(Device device, bool enabled)
	{
		try
		{
			if (device != null && Net != null && Net.IsActive && !Net.IsHost)
			{
				var deviceRef = BuildCapture.RefOf(device);
				Net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.DeviceEnabledIntent,
					AssetId = deviceRef.AssetId,
					X = deviceRef.X,
					Y = deviceRef.Y,
					Z = deviceRef.Z,
					Rotation = deviceRef.Rotation,
					VehicleEnabled = enabled
				}));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendDeviceEnabledIntent failed: {ex.Message}");
		}
	}

	private static void HandleDeviceIntent(NetMessage msg, int requesterPeerKey, bool recipeMode)
	{
		try
		{
			var building = ResolveBuildingRefMsg(msg);
			var device = building as Device;
			if (device == null)
			{
				MpOpContext.Reject("device_not_found");
				return;
			}
			if (!ReplayingJournal && !Permissions.Buildings)
			{
				MpOpContext.Reject("no_rights_buildings");
				return;
			}
			// Без CompanyRegistry.IsSeparate: CanModify сначала проверяет PersonalAuthorshipOnly
			// (в coop проверка компании тривиальна, а личный режим авторства — нет), и только
			// потом возвращает true для coop. С гардом личный режим в coop не действовал,
			// хотя HandleMineEnabledIntent/HandleFilterIntent/HandleDeviceSwapIntent/
			// HandleStorageItemIntent зовут DeviceIntentOwnershipOk безусловно.
			if (!DeviceIntentOwnershipOk(device))
			{
				MpOpContext.Reject(OwnershipPolicy.DenyReason(MpOpContext.ActorCompany(), device));
				return;
			}
			if (recipeMode)
			{
				if (!TryResolveDeviceRecipeForIntent(msg, device, out Recipe recipe))
				{
					return;
				}
				MutationJournal.NoteUncovered("device state; not invertible");
				device.Recipe = recipe;
			}
			else
			{
				MutationJournal.NoteUncovered("device state; not invertible");
				device.IsEnabled = msg.VehicleEnabled;
			}
			Production?.BroadcastDeviceNow(device);
		}
		catch (Exception ex)
		{
			MpOpContext.Fail("apply_error", "HandleDeviceIntent", ex);
		}
	}

	private static bool TryResolveDeviceRecipeForIntent(NetMessage msg, Device device, out Recipe recipe)
	{
		recipe = null;
		if (msg.ResearchId == 0)
		{
			return true;
		}
		var recipes = Manager<RecipeManager>.Current.GetRecipes();
		for (int i = 0; i < recipes.Count; i++)
		{
			if (recipes[i].AssetId == msg.ResearchId)
			{
				recipe = recipes[i];
				break;
			}
		}
		if (recipe == null)
		{
			MpLog.Info($"DEVICE-DENIED: unknown recipe {msg.ResearchId}");
			MpOpContext.Reject("device_recipe_unknown");
			return false;
		}
		if (recipe.Target != device.SharedData.RecipeTarget)
		{
			MpLog.Info("DEVICE-DENIED: recipe target mismatch");
			MpOpContext.Reject("device_recipe_mismatch");
			return false;
		}
		if (!recipe.IsCompatible(device))
		{
			MpLog.Info("DEVICE-DENIED: recipe incompatible with device");
			MpOpContext.Reject("device_recipe_mismatch");
			return false;
		}
		if (ReplayingJournal && recipe.Research != null && MpOpContext.ActorCompany() == null)
		{
			MpLog.Info("DEVICE-DENIED: recipe replay without trusted actor company");
			MpOpContext.Reject("no_company_assignment");
			return false;
		}
		if (!ResearchHelper.IsUnlocked(recipe.Research))
		{
			MpLog.Info("DEVICE-DENIED: recipe locked for actor company");
			MpOpContext.Reject("device_recipe_locked");
			return false;
		}
		return true;
	}

	public static void SendLoanIntent(bool borrow, int count)
	{
		try
		{
			// CanSubmitCommands обязателен: без него замороженный клиент (линк потерян)
			// отправлял заём в ретрай-очередь — «кредит из прошлого» применялся хостом
			// после реконнекта
			if (count > 0 && Net != null && Net.IsActive && !Net.IsHost && SessionController.CanSubmitCommands)
			{
				if (!Permissions.Check(Permissions.Finance, "mp_act_finance"))
				{
					return;
				}
				// LoanIntent перегружает общие поля NetMessage (PROTOCOL.md №68):
				// BuildPrice — флаг заёма (1 = borrow, 0 = repay), ResearchId — число шагов
				Net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.LoanIntent,
					BuildPrice = borrow ? 1 : 0,
					ResearchId = count,
					CompanyId = (byte)(Company.Current != null ? Company.Current.Id : 0)
				}));
				MpLog.Info($"LOAN intent: {(borrow ? "borrow" : "repay")} x{count}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendLoanIntent failed: {ex.Message}");
		}
	}

	private static void HandleCityFundIntent(NetMessage msg, int requesterPeerKey)
	{
		bool fundingStarted = false;
		try
		{
			var city = Manager<CityManager>.Current.FindById(msg.CityId);
			if (city == null)
			{
				MpLog.Info($"FUND-DENIED: city not found {msg.CityId}");
				MpOpContext.Reject("city_not_found");
				return;
			}
			bool replay = ReplayingJournal;
			double? recordedPrice = replay ? MpOpContext.JournalOpPriceOrNull : null;

			CityDemand selectedDemand = null;
			double fundingCost;
			bool canAcceptFunding;
			if (msg.DemandItemId != 0)
			{
				var demandItem = FindItemById(msg.DemandItemId);
				if (demandItem != null)
				{
					var demands = city.Demands;
					selectedDemand = demands?.GetOrDefault(demandItem);
				}
				if (selectedDemand == null)
				{
					MpLog.Info($"FUND-DENIED: demand not found city={msg.CityId} item={msg.DemandItemId}");
					MpOpContext.Reject("city_demand_not_found");
					return;
				}
				fundingCost = FundingPriceOf(replay, recordedPrice, () => selectedDemand.FundPrice);
				canAcceptFunding = FundingGateOpen(replay, selectedDemand.AcceptsFunding);
			}
			else
			{
				fundingCost = FundingPriceOf(replay, recordedPrice, () => city.FundPrice);
				canAcceptFunding = FundingGateOpen(replay, city.AcceptsFunding);
			}
			if (!canAcceptFunding)
			{
				MpLog.Info($"FUND-DENIED: not accepting (city={msg.CityId} item={msg.DemandItemId})");
				MpOpContext.Reject("city_funding_not_available");
				return;
			}

			var payingCompany = CompanyOfActorOrFallback(msg.CompanyId);
			if (payingCompany == null && (CompanyRegistry.IsSeparate || ReplayingJournal))
			{
				MpLog.Info("FUND-DENIED: actor without company assignment");
				MpOpContext.Reject("no_company_assignment");
				return;
			}
			payingCompany ??= Company.Current;
			if (payingCompany == null || BalanceChecked && !payingCompany.HasEnoughMoney(fundingCost))
			{
				MpLog.Info($"FUND-DENIED: not enough money ({fundingCost:0.##}) for '{(payingCompany?.Name) ?? "?"}'");
				MpOpContext.Reject("not_enough_money");
				return;
			}
			NoteFundingPrice(replay, fundingCost);

			// дедуп до мутаций (эталон TrackSync/TerrainSync): ChargeAndFund раньше
			// выполнялся до Post, и повторная доставка списывала деньги дважды
			if (!EconomyRouter.Post(
				((long)NetSafeActorPlayerId() << 40) | MpOpContext.CurrentOpSeq,
				CompanyRegistry.ByGameId(payingCompany.Id)?.Guid,
				EconomyRouter.Category.Other,
				0.0 - fundingCost,
				msg.DemandItemId != 0 ? "store fund intent" : "city fund intent"))
			{
				MpLog.Info($"LEDGER dup suppressed: city fund city={msg.CityId} item={msg.DemandItemId}");
				return;
			}
			fundingStarted = true;
			CityFundIntentSteps.ChargeAndFund(city, selectedDemand, payingCompany, fundingCost);
			if (!ReplayingJournal)
			{
				// Краш-реплей идёт до BeginHosting: рассылать некому — не трогаем
				// Unity-зависимые flush-пути рассылки в реплее.
				MoneySync.FlushMoneySync();
				WorldStateSync.FlushNow();
			}
			MpLog.Info($"FUND applied: city={msg.CityId} item={msg.DemandItemId} price={fundingCost:0.##} by '{payingCompany.Name}'");
		}
		catch (Exception ex)
		{
			MpLog.Error($"HandleCityFundIntent failed: {ex.Message}");
			if (fundingStarted)
			{
				// H-5: Fund() мог успеть частично изменить город до throw; деньги
				// возвращены, но откат города невозможен — фиксируем partial/taint.
				MpOpContext.Fail("apply_error", "HandleCityFundIntent", ex);
			}
			else
			{
				MpOpContext.Reject("apply_error");
			}
		}
	}

	// Цена финансирования: в реплее — записанная живая (население/инфляция откатаны),
	// без записи — считаем по текущему состоянию, как раньше.
	private static double FundingPriceOf(bool replay, double? recordedPrice, Func<double> livePrice)
	{
		if (replay && recordedPrice.HasValue)
		{
			return recordedPrice.Value;
		}
		return livePrice();
	}

	// AcceptsFunding (кулдаун/созревание города) — живое состояние мира, в реплее его
	// проверять нельзя: операция уже подтверждена хостом до падения.
	private static bool FundingGateOpen(bool replay, bool liveAvailable)
	{
		return replay || liveAvailable;
	}

	private static void NoteFundingPrice(bool replay, double fundingCost)
	{
		if (!replay && MpOpContext.CurrentOpSeq != 0)
		{
			MpOpContext.NoteJournalOpPrice(fundingCost);
		}
	}

	private static void HandleHqUpgradeIntent(NetMessage msg, int requesterPeerKey)
	{
		bool mutated = false;
		try
		{
			var company = CompanyOfActorOrFallback(msg.HqCompanyId);
			var headquarters = company?.Headquarters;
			if (headquarters == null)
			{
				MpLog.Info("HQ-UPGRADE-DENIED: no company/HQ");
				MpOpContext.Reject("no_company_assignment");
			}
			else if (!ReplayingJournal && !headquarters.CanUpgrade())
			{
				MpLog.Info(
					$"HQ-UPGRADE-DENIED: CanUpgrade=false (value {company.Value:F0} < next "
						+ $"{headquarters.GetCompanyValue(headquarters.Level + 1):F0})");
				MpOpContext.Reject("hq_upgrade_not_available");
			}
			else
			{
				if (ReplayingJournal)
				{
					// Upgrade() внутри снова проверяет CanUpgrade по Company.Value, а в
					// реплее стоимость компании откатана к сейву — применяем подтверждённый
					// уровень напрямую, сохраняя живую проверку CanUpgrade в ветке выше.
					MutationJournal.NoteUncovered("hq upgrade; not invertible");
					mutated = true;
					headquarters.SetLevel(headquarters.Level + 1);
				}
				else
				{
					MutationJournal.NoteUncovered("hq upgrade; not invertible");
					mutated = true;
					headquarters.Upgrade();
					WorldStateSync.FlushNow();
				}
				MpLog.Info($"HQ-UPGRADE applied: company '{company.Name}' -> уровень {headquarters.Level}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"HandleHqUpgradeIntent: {ex.Message}");
			if (mutated)
			{
				// H-4: Level++ уже прошёл (или мог пройти до throw) — не выдавать
				// «честный Reject» без отката; NoteUncovered выше переведёт Failed в taint.
				MpOpContext.Fail("apply_error", "HandleHqUpgradeIntent", ex);
			}
			else
			{
				MpOpContext.Reject("apply_error");
			}
		}
	}

	// Пороги автозамены из сети — только в разумном диапазоне: нулевой и отрицательный порог
	// износа означает «изношена всегда», и весь транспорт вечно ездит в депо на замену. Окно
	// игры предлагает множитель 1…2 и износ 10…300 процентов; здесь запас в разы
	private const float MaxReplacementMoneyThreshold = 100f;

	private const float MaxReplacementWearThreshold = 10f;

	private static bool ReplacementThresholdsSane(NetMessage msg)
	{
		if (msg.ReplacementMoneyThreshold != float.MinValue
			&& (float.IsNaN(msg.ReplacementMoneyThreshold) || msg.ReplacementMoneyThreshold <= 0f
				|| msg.ReplacementMoneyThreshold > MaxReplacementMoneyThreshold))
		{
			return false;
		}
		if (msg.ReplacementWearThreshold == float.MinValue)
		{
			return true;
		}
		return !float.IsNaN(msg.ReplacementWearThreshold) && msg.ReplacementWearThreshold > 0f
			&& msg.ReplacementWearThreshold <= MaxReplacementWearThreshold;
	}

	private static void HandleReplacementSettingsIntent(NetMessage msg, int requesterPeerKey)
	{
		try
		{
			// права + per-company: раньше любой клиент менял пороги ВСЕМ компаниям
			// без проверок
			if (!ReplayingJournal && !Permissions.Vehicles)
			{
				MpOpContext.Reject("no_rights_vehicles");
				return;
			}
			string companyGuid = msg.CompanyGuid;
			if (!CompanyRegistry.IsSeparate && !string.IsNullOrEmpty(companyGuid))
			{
				// В coop нет per-company контекста: непустой GUID от клиента не должен
				// создавать политики/строки в мете и рассылаться другим клиентам.
				MpLog.Info("REPLACEMENT-SETTINGS-DENIED: per-company guid is not valid in coop mode");
				MpOpContext.Reject("apply_error: per-company replacement policy unavailable in coop");
				return;
			}
			if (CompanyRegistry.IsSeparate && string.IsNullOrEmpty(companyGuid))
			{
				// fail-closed: пустой guid в separate раньше проваливался в глобальную ветку —
				// пороги любого клиента применялись ВСЕМ компаниям (паттерн deny из CompanyRegions)
				MpLog.Info("REPLACEMENT-SETTINGS-DENIED: no company context in separate mode");
				MpOpContext.Reject("no_company_context");
				return;
			}
			if (!string.IsNullOrEmpty(companyGuid) && CompanyRegistry.IsSeparate)
			{
				var actor = MpOpContext.ActorCompany();
				if (actor == null || !string.Equals(actor.Guid, companyGuid, StringComparison.Ordinal))
				{
					MpLog.Info($"REPLACEMENT-SETTINGS-DENIED: actor '{actor?.Name ?? "?"}' не владеет компанией {companyGuid}");
					MpOpContext.Reject("no_rights_other_company");
					return;
				}
			}
			if (!ReplacementThresholdsSane(msg))
			{
				MpLog.Info(
					$"REPLACEMENT-SETTINGS-DENIED: thresholds out of range (money {msg.ReplacementMoneyThreshold}, wear {msg.ReplacementWearThreshold})");
				MpOpContext.RejectApply("apply_error: replacement thresholds out of range");
				return;
			}
			var replacementManager = LazyManager<VehicleReplacementManager>.Current;
			bool perCompany = !string.IsNullOrEmpty(companyGuid) && CompanyRegistry.IsSeparate;
			// VT205-10: политику резолвим ДО первой мутации: null-ветка не должна
			// оставаться Rejected уже после записи глобальных порогов.
			ReplacementPolicy.CompanyPolicy policy = null;
			if (!string.IsNullOrEmpty(companyGuid))
			{
				policy = ReplacementPolicy.GetOrCreate(companyGuid);
				if (policy == null)
				{
					MpOpContext.Reject("apply_error: replacement policy unavailable");
					return;
				}
			}
			MutationJournal.NoteUncovered("replacement settings; not invertible");
			// per-company политика НЕ трогает глобальные пороги игры —
			// раньше порог компании A протекал в дефолт и резал машины других
			// компаний без собственной политики
			if (!perCompany)
			{
				if (msg.ReplacementMoneyThreshold != float.MinValue)
				{
					var vehicleType = (VehicleType)msg.ReplacementVehicleType;
					replacementManager.SetMoneyThreshold(vehicleType, msg.ReplacementMoneyThreshold);
					MpLog.Info($"REPLACEMENT-SETTINGS: money {vehicleType} = {msg.ReplacementMoneyThreshold} (глобально)");
				}
				if (msg.ReplacementWearThreshold != float.MinValue)
				{
					replacementManager.Defaults.WearThreshold = msg.ReplacementWearThreshold;
					replacementManager.Defaults.WearThresholdToggled = msg.ReplacementWearToggled;
					MpLog.Info(
						$"REPLACEMENT-SETTINGS: wear = {msg.ReplacementWearThreshold} toggled={msg.ReplacementWearToggled} (глобально)");
				}
			}
			// per-company политика (separate): свои пороги для машин своей компании
			if (policy != null)
			{
				if (msg.ReplacementMoneyThreshold != float.MinValue)
				{
					policy.MoneyMultiplier = msg.ReplacementMoneyThreshold;
				}
				if (msg.ReplacementWearThreshold != float.MinValue)
				{
					policy.WearThreshold = msg.ReplacementWearThreshold;
					policy.WearToggled = msg.ReplacementWearToggled;
				}
			}
			// в краш-реплее Net==null — бродкасты в реплее гасятся ReplayingJournal-гвардом
			// (инвариант HostApplySide), а живому хосту без аудитории слать некому
			if (!ReplayingJournal && Net != null && Net.IsActive && Net.HasAudience())
			{
				Net.Broadcast(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.ReplacementSettingsSync,
					ReplacementMoneyThreshold = msg.ReplacementMoneyThreshold,
					ReplacementVehicleType = msg.ReplacementVehicleType,
					ReplacementWearThreshold = msg.ReplacementWearThreshold,
					ReplacementWearToggled = msg.ReplacementWearToggled,
					CompanyGuid = companyGuid
				}));
			}
		}
		catch (Exception ex)
		{
			// без Reject сбой применения резолвился APPLIED — клиент получал ack OK
			// VT205-10: мутации порогов уже могли произойти — Failed → Rollback(нет
			// инверсий, NoteUncovered) → MpTaint, а не Rejected с живой мутацией.
			MpOpContext.Fail("apply_error", "HandleReplacementSettingsIntent", ex);
		}
	}

	private static void ApplyReplacementSettingsSync(NetMessage msg)
	{
		try
		{
			if (!CompanyRegistry.IsSeparate && !string.IsNullOrEmpty(msg.CompanyGuid))
			{
				MpLog.Info("REPLACEMENT-SETTINGS-SYNC ignored: per-company guid in coop mode");
				return;
			}
			var replacementManager = LazyManager<VehicleReplacementManager>.Current;
			bool perCompanyApply = !string.IsNullOrEmpty(msg.CompanyGuid) && CompanyRegistry.IsSeparate;
			bool applying = VehicleReplacementManager_SetMoneyThreshold_Patch.Applying;
			VehicleReplacementManager_SetMoneyThreshold_Patch.Applying = true;
			try
			{
				// per-company НЕ пишет глобальные пороги (см. интент-хендлер)
				if (!perCompanyApply)
				{
					if (msg.ReplacementMoneyThreshold != float.MinValue)
					{
						var vehicleType = (VehicleType)msg.ReplacementVehicleType;
						replacementManager.SetMoneyThreshold(vehicleType, msg.ReplacementMoneyThreshold);
					}
					if (msg.ReplacementWearThreshold != float.MinValue)
					{
						replacementManager.Defaults.WearThreshold = msg.ReplacementWearThreshold;
						replacementManager.Defaults.WearThresholdToggled = msg.ReplacementWearToggled;
					}
				}
			}
			finally
			{
				VehicleReplacementManager_SetMoneyThreshold_Patch.Applying = applying;
			}
			// per-company политика приезжает тем же сообщением
			if (!string.IsNullOrEmpty(msg.CompanyGuid))
			{
				var policy = ReplacementPolicy.GetOrCreate(msg.CompanyGuid);
				if (policy == null)
				{
					return;
				}
				if (msg.ReplacementMoneyThreshold != float.MinValue)
				{
					policy.MoneyMultiplier = msg.ReplacementMoneyThreshold;
				}
				if (msg.ReplacementWearThreshold != float.MinValue)
				{
					policy.WearThreshold = msg.ReplacementWearThreshold;
					policy.WearToggled = msg.ReplacementWearToggled;
				}
			}
			MpLog.Dbg("REPLACEMENT-SETTINGS-SYNC applied");
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyReplacementSettingsSync: {ex.Message}");
		}
	}

	// Приватный словарь узлов сети складов игры — FieldInfo резолвим один раз:
	// HandleStorageLinkIntent читает его на каждый линк-интент, а повторный
	// GetField в каждом сообщении только аллоцирует. Публичного lookup по id
	// у StorageNetworkManager нет, поэтому рефлексия неизбежна; null при
	// переименовании поля игрой уходит в reject ниже (fail-closed).
	private static readonly FieldInfo IdToNodeField = typeof(StorageNetworkManager).GetField("_idToNode",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static void HandleStorageLinkIntent(NetMessage msg, int requesterPeerKey)
	{
		try
		{
			var networkManager = LazyManager<StorageNetworkManager>.Current;
			var nodesById = IdToNodeField?.GetValue(networkManager) as IDictionary;
			object sourceNodeLookup;
			if (nodesById == null)
			{
				sourceNodeLookup = null;
			}
			else
			{
				object sourceEntry = nodesById[msg.SourceNodeId];
				sourceNodeLookup = (sourceEntry is IStorageNetworkNode) ? sourceEntry : null;
			}
			var sourceNode = (IStorageNetworkNode)sourceNodeLookup;
			object targetNodeLookup;
			if (nodesById == null)
			{
				targetNodeLookup = null;
			}
			else
			{
				object targetEntry = nodesById[msg.TargetNodeId];
				targetNodeLookup = (targetEntry is IStorageNetworkNode) ? targetEntry : null;
			}
			var targetNode = (IStorageNetworkNode)targetNodeLookup;
			if (sourceNode == null || targetNode == null)
			{
				MpLog.Info($"LINK-DENIED: node not found {msg.SourceNodeId}->{msg.TargetNodeId}");
				MpOpContext.Reject("storage_node_not_found");
				return;
			}
			if (CompanyRegistry.IsSeparate)
			{
				var actorCompany = CompanyOfActorOrFallback(msg.CompanyId);
				// fail-closed: null-актор (ActorCompany отсоединилась) раньше обходил
				// проверку владения и переключал чужие линки — родные хендлеры
				// loan/city fund такого актора отвергают
				if (actorCompany == null)
				{
					MpLog.Info("LINK-DENIED: actor without company assignment");
					MpOpContext.Reject("no_company_assignment");
					return;
				}
				if (!LinkOwnedByCompany(sourceNode, actorCompany) || !LinkOwnedByCompany(targetNode, actorCompany))
				{
					MpLog.Info($"LINK-DENIED: foreign nodes {msg.SourceNodeId}->{msg.TargetNodeId}");
					MpOpContext.Reject("no_rights_other_company");
					return;
				}
			}
			// единая политика владения файла (как у device-хендлеров через
			// DeviceIntentOwnershipOk): OwnCompanyOnly/PersonalAuthorshipOnly действуют
			// и в coop — раньше вне separate линки не проверялись вовсе; реплей
			// байпасится внутри OwnershipPolicy.CanModify
			if (!DeviceIntentOwnershipOk(LinkBuildingOf(sourceNode)) || !DeviceIntentOwnershipOk(LinkBuildingOf(targetNode)))
			{
				MpLog.Info($"LINK-DENIED: ownership policy {msg.SourceNodeId}->{msg.TargetNodeId}");
				MpOpContext.Reject(OwnershipPolicy.DenyReasonForGroup());
				return;
			}
			// VT205-10: линк складов необратим; сбой после SetIsEnabled → Failed/taint.
			MutationJournal.NoteUncovered("storage link; not invertible");
			networkManager.SetIsEnabled(sourceNode, targetNode, msg.LinkEnabled);
		}
		catch (Exception ex)
		{
			MpOpContext.Fail("apply_error", "HandleStorageLinkIntent", ex);
		}
	}

	// Узел сети складов как здание: сам склад — Building, вложенный узел —
	// Component внутри родительского здания. Общая точка для сверки компании
	// (LinkOwnedByCompany) и политики владения (DeviceIntentOwnershipOk)
	private static Building LinkBuildingOf(IStorageNetworkNode node)
	{
		try
		{
			if (node is Building building)
			{
				return building;
			}
			var nodeComponent = node as Component;
			return nodeComponent.OrNull()?.GetComponentInParent<Building>();
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModEntry.LinkBuildingOf", swallowed);
			return null;
		}
	}

	private static bool LinkOwnedByCompany(IStorageNetworkNode node, Company company)
	{
		try
		{
			var building = LinkBuildingOf(node);
			return building != null && building.Company == company;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModEntry.LinkOwnedByCompany", swallowed);
			return false;
		}
	}

	private static void HandleLoanIntent(NetMessage msg, int requesterPeerKey)
	{
		try
		{
			// перегруженные поля LoanIntent (см. SendLoanIntent): BuildPrice — флаг заёма,
			// ResearchId — число шагов
			bool isBorrow = msg.BuildPrice > 0.0;
			int count = msg.ResearchId;
			var company = CompanyOfActorOrFallback(msg.CompanyId);
			if (CompanyRegistry.IsSeparate && company == null)
			{
				MpLog.Info("LOAN-DENIED: actor without company assignment");
				MpOpContext.Reject("no_company_assignment");
				return;
			}
			if (!ReplayingJournal)
			{
				company ??= CompanyResolver.Resolve(msg.CompanyId);
			}
			if (company == null || count <= 0)
			{
				// молчаливый return резолвился как APPLIED и попадал в OpJournal,
				// хотя заём не применён — соседние invalid-ветки зовут Reject
				MpLog.Info($"LOAN-DENIED: invalid request (company={(company != null ? company.Name : "?")}, count={count})");
				MpOpContext.Reject("apply_error");
				return;
			}
			if (!ReplayingJournal)
			{
				var rejection = isBorrow
					? LoanRules.ValidateBorrow(count, company.LoanCount, company.MaxLoanCount)
					: LoanRules.ValidateRepay(count, company.LoanCount, company.Money, company.LoanStep);
				if (rejection != null)
				{
					MpLog.Info($"LOAN denied: {(isBorrow ? "borrow" : "repay")} x{count} for '{company.Name}' "
						+ $"(loanCount={company.LoanCount}, money={company.Money:F0})");
					MpOpContext.Reject(rejection);
					return;
				}
			}
			// дедуп до мутаций (эталон TrackSync/TerrainSync): результат Post раньше
			// игнорировался, и повторная доставка проводила заём дважды
			if (!EconomyRouter.Post(((long)NetSafeActorPlayerId() << 40) | MpOpContext.CurrentOpSeq, CompanyRegistry.ByGameId(company.Id)?.Guid,
				EconomyRouter.Category.Loan, isBorrow ? (company.LoanStep * count) : ((0.0 - company.LoanStep) * count),
				"loan intent"))
			{
				MpLog.Info($"LEDGER dup suppressed: loan intent company={company.Id} x{count}");
				return;
			}
			if (isBorrow)
			{
				company.Borrow(count);
			}
			else
			{
				company.Repay(count);
			}
			if (!ReplayingJournal)
			{
				// В реплее Net ещё не поднят: FlushMoneySync — no-op; пропускаем, чтобы
				// реплей не заходил в Unity-зависимый путь рассылки.
				MoneySync.FlushMoneySync();
			}
			MpLog.Info($"LOAN applied: {(isBorrow ? "borrow" : "repay")} x{count} for '{company.Name}'");
		}
		catch (Exception ex)
		{
			MpLog.Error($"HandleLoanIntent failed: {ex.Message}");
			MpOpContext.Reject("apply_error");
		}
	}
}
