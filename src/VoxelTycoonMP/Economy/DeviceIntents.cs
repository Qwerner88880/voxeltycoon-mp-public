using System;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Recipes;
using VoxelTycoon.Researches;
using VoxelTycoon.Serialization;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

// Запросы гостей по устройствам, фильтрам, складским зданиям и шахтам: права и владение проверяет хост.
public static class DeviceIntents
{
	internal static void HandleDeviceSwapIntent(NetMessage msg, int requesterPeerKey)
	{
		try
		{
			var building = CommandHelpers.ResolveBuildingRefMsg(msg);
			var device = building as Device;
			if (device == null)
			{
				MpOpContext.Reject("device_not_found");
				return;
			}
			if (!ModEntry.ReplayingJournal && !Permissions.Buildings)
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
				ModEntry.Production?.BroadcastDeviceNow(device);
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

	internal static void HandleFilterIntent(NetMessage msg, int requesterPeerKey)
	{
		try
		{
			var building = CommandHelpers.ResolveBuildingRefMsg(msg);
			if (building == null)
			{
				MpOpContext.Reject("device_not_found");
				return;
			}
			if (!ModEntry.ReplayingJournal && !Permissions.Buildings)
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
				filterItem = CommandHelpers.FindItemById(msg.CargoItemId);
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
					ModEntry.Production?.BroadcastBuildingNow(connector);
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
					ModEntry.Production?.BroadcastBuildingNow(filter);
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

	internal static void HandleStorageItemIntent(NetMessage msg, int requesterPeerKey)
	{
		try
		{
			var building = CommandHelpers.ResolveBuildingRefMsg(msg);
			var storageBuilding = building as StorageNetworkBuilding;
			if (storageBuilding == null)
			{
				if (ModEntry.HostApplySide)
				{
					MpOpContext.Reject("device_not_found");
				}
				return;
			}
			// права — на живом хосте; реплею журналу доверяем
			// (Net==null в реплее валил хендлер NRE — storage-item не восстанавливался)
			if (ModEntry.HostApplySide && !ModEntry.ReplayingJournal)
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
				cargoItem = CommandHelpers.FindItemById(msg.CargoItemId);
				if (cargoItem == null)
				{
					if (ModEntry.HostApplySide)
					{
						MpOpContext.Reject("storage_item_unknown");
					}
					return;
				}
				if (!LazyManager<StorageManager>.Current.TryGetStorage(storageBuilding.AssetId, cargoItem, out storage))
				{
					if (ModEntry.HostApplySide)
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
			if (ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.IsHost && ModEntry.Net.HasAudience())
			{
				ModEntry.Net.Broadcast(MpJson.Serialize(msg));
			}
		}
		catch (Exception ex)
		{
			MpOpContext.Fail("apply_error", "HandleStorageItemIntent", ex);
		}
	}

	internal static void HandleMineEnabledIntent(NetMessage msg, int requesterPeerKey)
	{
		try
		{
			var building = CommandHelpers.ResolveBuildingRefMsg(msg);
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
				if (!ModEntry.ReplayingJournal && !Permissions.Buildings)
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
			if (!ModEntry.ReplayingJournal && !Permissions.Buildings)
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
			ModEntry.Production?.BroadcastBuildingNow(mine);
		}
		catch (Exception ex)
		{
			MpOpContext.Fail("apply_error", "HandleMineEnabledIntent", ex);
		}
	}

	internal static bool DeviceIntentOwnershipOk(Building building)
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
			if (device != null && ModEntry.Net != null && ModEntry.Net.IsActive && !ModEntry.Net.IsHost)
			{
				var deviceRef = BuildCapture.RefOf(device);
				ModEntry.Net.SendToHost(MpJson.Serialize(new NetMessage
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
			if (device != null && ModEntry.Net != null && ModEntry.Net.IsActive && !ModEntry.Net.IsHost)
			{
				var deviceRef = BuildCapture.RefOf(device);
				ModEntry.Net.SendToHost(MpJson.Serialize(new NetMessage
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

	internal static void HandleDeviceIntent(NetMessage msg, int requesterPeerKey, bool recipeMode)
	{
		try
		{
			var building = CommandHelpers.ResolveBuildingRefMsg(msg);
			var device = building as Device;
			if (device == null)
			{
				MpOpContext.Reject("device_not_found");
				return;
			}
			if (!ModEntry.ReplayingJournal && !Permissions.Buildings)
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
			ModEntry.Production?.BroadcastDeviceNow(device);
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
		if (ModEntry.ReplayingJournal && recipe.Research != null && MpOpContext.ActorCompany() == null)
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
}
