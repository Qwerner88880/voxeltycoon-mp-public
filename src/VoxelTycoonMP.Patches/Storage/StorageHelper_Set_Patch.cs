using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Storages;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Смена хранимого груза (переоборудование хранилища): клиент шлёт просьбу хосту.
[HarmonyPatch(typeof(StorageHelper), "Set")]
public static class StorageHelper_Set_Patch
{
	public static bool Applying;

	private static bool Prefix(IRefitableStorageProvider storageProvider, bool refitable, Storage storage)
	{
		if (Applying)
		{
			return true;
		}
		// Хост: собственное переоснащение склада надо РАЗОСЛАТЬ. Раньше ветка хоста стояла ниже
		// DecideClientIntent, а тот для хоста отвечает «выполнить оригинал» и выходил раньше —
		// рассылка была недостижима, и у клиента выбранный хостом ресурс на складе не появлялся
		// (в обратную сторону, от клиента, всё работало).
		var hostNet = ModEntry.Net;
		if (hostNet != null && hostNet.IsActive && hostNet.IsHost)
		{
			HostBroadcastStorageSet(storageProvider, refitable, storage);
			return true;
		}
		try
		{
			switch (ModEntry.DecideClientIntent())
			{
				case ModEntry.ClientIntentDecision.RunOriginal:
					return true;
				case ModEntry.ClientIntentDecision.Block:
					ModEntry.NotifyIntentBlocked();
					return false;
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("StorageHelper_Set_Patch.Prefix", swallowed);
			// активный клиент: без решения не мутируем локально (иначе склад
			// переоснащался только у клиента, мимо хоста)
			var failNet = ModEntry.Net;
			return failNet == null || !failNet.IsActive || failNet.IsHost;
		}
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive)
			{
				return true;
			}
			// Вагон (окно машины, вкладка «Подробно»): VehicleUnit тоже реализует
			// IRefitableStorageProvider. Локальное переоснащение откатывал ближайший снимок
			// ProductionSync (у хоста склад вагона прежний) — менять его может только хост.
			if (storageProvider is VehicleUnit unit)
			{
				return HandleVehicleUnit(unit, refitable, storage);
			}
			var storageBuilding = storageProvider as StorageNetworkBuilding;
			if (storageBuilding == null)
			{
				// нераспознанный владелец хранилища: мимо хоста мир клиента не меняем
				ModEntry.NotifyIntentBlocked();
				return false;
			}
			if (!CanControl(storageBuilding))
			{
				return false;
			}
			var storageRef = BuildCapture.RefOf(storageBuilding);
			net.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.StorageItemIntent,
				AssetId = storageRef.AssetId,
				X = storageRef.X,
				Y = storageRef.Y,
				Z = storageRef.Z,
				Rotation = storageRef.Rotation,
				CargoItemId = (storage != null && storage.Item != null) ? storage.Item.AssetId : 0,
				Refitable = refitable
			}));
			return false;
		}
		catch (Exception ex)
		{
			MpLog.Error($"StorageHelper_Set_Patch: {ex.Message}");
			return false;
		}
	}

	private static void HostBroadcastStorageSet(IRefitableStorageProvider storageProvider, bool refitable, Storage storage)
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive)
			{
				var storageBuilding = storageProvider as StorageNetworkBuilding;
				if (storageBuilding != null)
				{
					var storageRef = BuildCapture.RefOf(storageBuilding);
					string json = MpJson.Serialize(new NetMessage
					{
						Type = MsgType.StorageItemIntent,
						AssetId = storageRef.AssetId,
						X = storageRef.X,
						Y = storageRef.Y,
						Z = storageRef.Z,
						Rotation = storageRef.Rotation,
						CargoItemId = (storage != null && storage.Item != null) ? storage.Item.AssetId : 0,
						Refitable = refitable
					});
					// Собственное переоснащение хоста идёт мимо клиентского op-потока: без записи
					// в журнал операций краш-восстановление теряло его — реплей применит запись
					// тем же хендлером (права в реплее доверяются журналу). Внутри применения
					// чужой команды (CurrentOpSeq != 0) журналируется сама команда (паттерн
					// TrackBuildSync.Finish); реплей в сюда не попадает — Applying в хендлере
					if (MpOpContext.CurrentOpSeq == 0)
					{
						OperationStreams.BumpWorldSeq();
						OpJournal.Append(OperationStreams.WorldSeq, json);
					}
					if (net.HasAudience())
					{
						net.Broadcast(json);
					}
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"HostBroadcastStorageSet: {ex.Message}");
		}
	}

	// Клиент: просьба переоснащения вагона. Локально не применяем — придёт снимок хоста.
	private static bool SendVehicleUnitStorageIntent(VehicleUnit unit, bool refitable, Storage storage)
	{
		var vehicle = unit.Vehicle;
		var unitIndex = -1;
		if (vehicle != null)
		{
			var units = vehicle.Units;
			for (int i = 0; i < units.Count; i++)
			{
				if (ReferenceEquals(units[i], unit))
				{
					unitIndex = i;
					break;
				}
			}
		}
		if (unitIndex < 0)
		{
			// Вагон отсоединён от машины либо выпал из состава (рассинхрон): UnitIndex
			// не резолвится, интент слать не на что. «Подождите готовности» лгало — сюда
			// попадаем уже с решением SendIntent (подключение готово), ожидание не поможет:
			// состав доедет синхронизацией, поэтому тихий отказ с диагностическим логом.
			MpLog.Info($"StorageHelper_Set_Patch: vehicle unit not found in consist (vehicle {(vehicle == null ? "<null>" : vehicle.Id.ToString())}), refit intent not sent");
			return false;
		}
		var net = ModEntry.Net;
		net.SendToHost(MpJson.Serialize(new NetMessage
		{
			Type = MsgType.VehicleUnitStorageIntent,
			VehicleId = vehicle.Id,
			UnitIndex = unitIndex,
			CargoItemId = (storage != null && storage.Item != null) ? storage.Item.AssetId : 0,
			Refitable = refitable
		}));
		return false;
	}

	// Вагон: черновик редактора состава меняется локально, вагон машины в мире — через хоста
	private static bool HandleVehicleUnit(VehicleUnit unit, bool refitable, Storage storage)
	{
		// Черновик (покупка, правка): машина ещё не в мире, хосту посылать нечего — интент
		// с её id хост отвергал с тостом, а груз локально не ставился, и снимок состава для
		// покупки нёс «авто» вместо выбранного
		if (IsDraftUnit(unit))
		{
			return true;
		}
		return SendVehicleUnitStorageIntent(unit, refitable, storage);
	}

	// Вагон машины, которую ещё не купили: редактор состава работает с копией из депо.
	// Игра регистрирует черновик в том же реестре, что и машины мира, — «нет в реестре»
	// было всегда ложно. Тем же признаком пользуется снимок покупки и гость (BuyTime
	// приходит с ним)
	private static bool IsDraftUnit(VehicleUnit unit)
	{
		var vehicle = unit.Vehicle;
		return vehicle != null && !vehicle.IsBought;
	}

	private static bool CanControl(Building building)
	{
		try
		{
			if (CompanyRegistry.IsSeparate && building.Company != null && Company.Current != null && building.Company != Company.Current)
			{
				ModEntry.ShowNotification(MpStrings.Get("mp_foreign_object_denied"));
				return false;
			}
			return Permissions.Check(Permissions.Buildings, "mp_act_build_buildings");
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("StorageHelper_Set_Patch.CanControl", swallowed);
			return false;
		}
	}
}
