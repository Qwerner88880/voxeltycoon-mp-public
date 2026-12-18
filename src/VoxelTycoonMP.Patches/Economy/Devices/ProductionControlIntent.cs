using System;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Researches;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Клиент: отправка хосту команд управления производством (порты устройства, фильтр, включение шахты).
public static class ProductionControlIntent
{
	public static void SendSwapConnections(Device device, TrackConnection c1, TrackConnection c2)
	{
		try
		{
			var net = ModEntry.Net;
			if (device != null && net != null && net.IsActive && !net.IsHost && c1 != null && c2 != null && CanControl(device))
			{
				var deviceRef = BuildCapture.RefOf(device);
				// Рефы портов собираем до отправки: при сбое ConnectionRefOf (null, причина уже
				// залогирована Swallowed) интент с null-рефами хост всё равно отверг бы как
				// device_connection_not_found — молча отменяем локально, без лишнего roundtrip
				var c1Ref = ConnectionRefOf(c1);
				var c2Ref = ConnectionRefOf(c2);
				if (c1Ref == null || c2Ref == null)
				{
					return;
				}
				net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.DeviceSwapIntent,
					AssetId = deviceRef.AssetId,
					X = deviceRef.X,
					Y = deviceRef.Y,
					Z = deviceRef.Z,
					Rotation = deviceRef.Rotation,
					SignalConnection = c1Ref,
					CargoConnection = c2Ref
				}));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendSwapConnections: {ex.Message}");
		}
	}

	private static TrackRefDto ConnectionRefOf(TrackConnection connection)
	{
		try
		{
			var track = connection.Track;
			return new TrackRefDto
			{
				AssetId = track.AssetId,
				X = track.Position.X,
				Y = track.Position.Y,
				Z = track.Position.Z,
				Rotation = (int)track.Rotation,
				Shape = BuildCapture.ShapeOf(track),
				ConnectionIndex = connection.Index
			};
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ProductionControlIntent.ConnectionRefOf", swallowed);
			return null;
		}
	}

	public static void SendFilter(Building building, Item item, bool isConnector)
	{
		try
		{
			var net = ModEntry.Net;
			if (building != null && net != null && net.IsActive && !net.IsHost && CanControl(building))
			{
				var buildingRef = BuildCapture.RefOf(building);
				net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.FilterIntent,
					AssetId = buildingRef.AssetId,
					X = buildingRef.X,
					Y = buildingRef.Y,
					Z = buildingRef.Z,
					Rotation = buildingRef.Rotation,
					CargoItemId = item?.AssetId ?? 0,
					SaveFreshCopy = isConnector
				}));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendFilter: {ex.Message}");
		}
	}

	public static void SendMineEnabled(Mine mine, bool enabled)
	{
		try
		{
			var net = ModEntry.Net;
			if (mine != null && net != null && net.IsActive && !net.IsHost && CanControl(mine))
			{
				var mineRef = BuildCapture.RefOf(mine);
				net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.MineEnabledIntent,
					AssetId = mineRef.AssetId,
					X = mineRef.X,
					Y = mineRef.Y,
					Z = mineRef.Z,
					Rotation = mineRef.Rotation,
					VehicleEnabled = enabled
				}));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendMineEnabled: {ex.Message}");
		}
	}

	// тумблер лаборатории едет тем же MineEnabledIntent (тот же класс операции —
	// ToHost+Command+Buildings), отдельный тип сообщения не нужен; Lab объявляет
	// собственный IsEnabled (не Device)
	public static void SendLabEnabled(Lab lab, bool enabled)
	{
		try
		{
			var net = ModEntry.Net;
			if (lab != null && net != null && net.IsActive && !net.IsHost && CanControl(lab))
			{
				var labRef = BuildCapture.RefOf(lab);
				net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.MineEnabledIntent,
					AssetId = labRef.AssetId,
					X = labRef.X,
					Y = labRef.Y,
					Z = labRef.Z,
					Rotation = labRef.Rotation,
					VehicleEnabled = enabled
				}));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendLabEnabled: {ex.Message}");
		}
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
			MpLog.Swallowed("ProductionControlIntent.CanControl", swallowed);
			return false;
		}
	}
}
