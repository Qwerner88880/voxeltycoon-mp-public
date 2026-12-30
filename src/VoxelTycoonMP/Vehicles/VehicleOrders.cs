using System;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Приказы машине от гостя: в депо, пропустить остановку, развернуться, проехать светофор, убрать
/// разбитую, как часто обслуживать. Ведёт машину хост, поэтому гость у себя ничего не меняет, а видит
/// итог в обычных сообщениях о машине.</summary>
internal static class VehicleOrders
{
	internal static bool IsGuest => ModEntry.Net != null && ModEntry.Net.IsActive && !ModEntry.Net.IsHost;

	internal static void Send(Vehicle vehicle, VehicleOrder order, VehicleDepot depot = null, byte value = 0)
	{
		if (!SessionController.CanSubmitCommands)
		{
			ModEntry.NotifyIntentBlocked();
			return;
		}
		if (vehicle == null || !Permissions.Check(Permissions.Vehicles, "mp_act_edit_vehicles"))
		{
			return;
		}
		MpLog.Info($"Action: vehicle {vehicle.Id} order {order} value={value}{(depot != null ? $" depot={depot.Position}" : "")} -> host");
		ModEntry.Net.SendToHost(MpJson.Serialize(new NetMessage
		{
			Type = MsgType.VehicleSetEnabledIntent,
			VehicleId = vehicle.Id,
			VehicleEnabled = vehicle.IsEnabled,
			VehicleOrder = order,
			VehicleOrderValue = value,
			DepotRef = depot != null ? BuildCapture.RefOf(depot) : null
		}));
	}

	/// <summary>Хост: null — приказ исполнен, иначе код отказа. Приказ, который уже не к месту
	/// (заказ в депо выполнен, остановка пройдена), — не отказ.</summary>
	internal static string Apply(Vehicle vehicle, NetMessage msg)
	{
		MutationJournal.NoteUncovered($"vehicle order {msg.VehicleOrder}; not invertible");
		switch (msg.VehicleOrder)
		{
			case VehicleOrder.GoToDepot:
				return SendToDepot(vehicle, msg.DepotRef);
			case VehicleOrder.CancelDepot:
				if (vehicle.Schedule.OverrideTask is DriveToDepotOverrideTask)
				{
					vehicle.Schedule.RemoveOverrideTask();
				}
				return null;
			case VehicleOrder.SkipStop:
				vehicle.Schedule.SkipTask();
				return null;
			case VehicleOrder.TurnAround:
				return TurnAround(vehicle);
			case VehicleOrder.PassSignal when vehicle is Train train:
				train.IgnoreSignals = true;
				return null;
			case VehicleOrder.RemoveWreck when vehicle.IsWrecked:
				vehicle.Remove();
				return null;
			case VehicleOrder.ServiceFrequency when Enum.IsDefined(typeof(VehicleServiceFrequency), (int)msg.VehicleOrderValue):
				vehicle.ServiceFrequency = (VehicleServiceFrequency)msg.VehicleOrderValue;
				VehicleSync.SendLifecycleAdded(vehicle);
				return null;
			default:
				return "vehicle_enable_failed";
		}
	}

	private static string TurnAround(Vehicle vehicle)
	{
		if (vehicle.IsFlipping)
		{
			vehicle.CancelFlip();
			return null;
		}
		if (!vehicle.CanFlip || !vehicle.IsAttached || vehicle.IsWrecked)
		{
			return "vehicle_enable_failed";
		}
		vehicle.Flip();
		return null;
	}

	private static string SendToDepot(Vehicle vehicle, BuildingRefDto depotRef)
	{
		if (!(BuildCapture.FindByRef(depotRef) is VehicleDepot depot))
		{
			return "tow_depot_not_found";
		}
		if (!vehicle.IsAttached || vehicle.IsWrecked || !depot.CanServeVehicle(vehicle.Consist))
		{
			return "vehicle_enable_failed";
		}
		if (!ModEntry.ReplayingJournal && !OwnershipPolicy.CanModify(MpOpContext.ActorCompany(), depot))
		{
			return OwnershipPolicy.DenyReason(MpOpContext.ActorCompany(), depot);
		}
		var order = new DriveToDepotOverrideTask(vehicle);
		order.Initialize(depot);
		vehicle.Schedule.PushOverrideTask(order);
		return null;
	}
}
