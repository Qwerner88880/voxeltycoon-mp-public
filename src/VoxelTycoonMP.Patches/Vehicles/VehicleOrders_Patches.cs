using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Game.UI.FleetWindowContent;
using VoxelTycoon.Game.UI.VehicleWear;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Кнопки приказов машине у гостя: вместо своей копии машины приказ получает хост (VehicleOrders)
[HarmonyPatch(typeof(SendToDepotTool), "OnPicked")]
public static class SendToDepotTool_OnPicked_Patch
{
	private static bool Prefix(Vehicle vehicle, VehicleDepot depot)
	{
		if (!VehicleOrders.IsGuest)
		{
			return true;
		}
		VehicleOrders.Send(vehicle, VehicleOrder.GoToDepot, depot);
		return false;
	}
}

[HarmonyPatch(typeof(VehicleDepotHelper), nameof(VehicleDepotHelper.TrySendToNearestDepot))]
public static class VehicleDepotHelper_TrySendToNearestDepot_Patch
{
	private static bool Prefix(Vehicle vehicle, ref bool __result)
	{
		if (!VehicleOrders.IsGuest)
		{
			return true;
		}
		var nearest = VehicleDepotHelper.GetNearestDepot(vehicle, out _);
		__result = nearest != null;
		if (__result)
		{
			VehicleOrders.Send(vehicle, VehicleOrder.GoToDepot, nearest);
		}
		return false;
	}
}

[HarmonyPatch(typeof(VehicleWindowHeaderView), "TryCancelGoHome")]
public static class VehicleWindowHeaderView_TryCancelGoHome_Patch
{
	private static bool Prefix(VehicleWindowHeaderView __instance, Vehicle ____vehicle)
	{
		if (!VehicleOrders.IsGuest || __instance.Tool != null)
		{
			return true;
		}
		if (VehicleDepotHelper.IsGoingToDepot(____vehicle))
		{
			VehicleOrders.Send(____vehicle, VehicleOrder.CancelDepot);
		}
		return false;
	}
}

[HarmonyPatch(typeof(VehicleWindowHeaderView), nameof(VehicleWindowHeaderView.SkipTask))]
public static class VehicleWindowHeaderView_SkipTask_Patch
{
	private static bool Prefix(Vehicle ____vehicle)
	{
		return VehicleOrderButton.RunLocally(____vehicle, VehicleOrder.SkipStop);
	}
}

[HarmonyPatch(typeof(VehicleWindowHeaderView), nameof(VehicleWindowHeaderView.ToggleFlip))]
public static class VehicleWindowHeaderView_ToggleFlip_Patch
{
	private static bool Prefix(Vehicle ____vehicle)
	{
		return VehicleOrderButton.RunLocally(____vehicle, VehicleOrder.TurnAround);
	}
}

[HarmonyPatch(typeof(VehicleWindowHeaderView), nameof(VehicleWindowHeaderView.ToggleIgnoreSignals))]
public static class VehicleWindowHeaderView_ToggleIgnoreSignals_Patch
{
	private static bool Prefix(Vehicle ____vehicle, bool toggleOff)
	{
		return toggleOff ? !VehicleOrders.IsGuest : VehicleOrderButton.RunLocally(____vehicle, VehicleOrder.PassSignal);
	}
}

[HarmonyPatch(typeof(VehicleWindowHeaderView), nameof(VehicleWindowHeaderView.Remove))]
public static class VehicleWindowHeaderView_Remove_Patch
{
	private static bool Prefix(Vehicle ____vehicle)
	{
		return VehicleOrderButton.RunLocally(____vehicle, VehicleOrder.RemoveWreck);
	}
}

[HarmonyPatch(typeof(FleetWindowPageFooter), "CancelSendToDepot")]
public static class FleetWindowPageFooter_CancelSendToDepot_Patch
{
	private static bool Prefix(FleetWindowPage ____page)
	{
		if (!VehicleOrders.IsGuest)
		{
			return true;
		}
		foreach (var vehicle in VehicleOrderButton.SelectedIn(____page).Where(VehicleDepotHelper.IsGoingToDepot))
		{
			VehicleOrders.Send(vehicle, VehicleOrder.CancelDepot);
		}
		return false;
	}
}

[HarmonyPatch(typeof(FleetWindowPageFooter), "CancelReleaseVehicles")]
public static class FleetWindowPageFooter_CancelReleaseVehicles_Patch
{
	private static bool Prefix(FleetWindowPage ____page)
	{
		if (!VehicleOrders.IsGuest)
		{
			return true;
		}
		foreach (var vehicle in VehicleOrderButton.SelectedIn(____page).Where(vehicle => vehicle.IsInDepot && vehicle.IsEnabled))
		{
			vehicle.SetIsEnabled(false, 0);
		}
		return false;
	}
}

// Как часто обслуживать: выбор хоста гость узнаёт из сообщения о машине
[HarmonyPatch(typeof(VehicleWearServiceIntervalPickerContent), "SetFrequency")]
public static class VehicleWearServiceIntervalPickerContent_SetFrequency_Patch
{
	private static bool Prefix(VehicleServiceFrequency frequency, ILookup<VehicleServiceFrequency, Vehicle> ____frequencyToVehicles)
	{
		if (!VehicleOrders.IsGuest)
		{
			return true;
		}
		foreach (var vehicle in ____frequencyToVehicles.SelectMany(group => group))
		{
			VehicleOrders.Send(vehicle, VehicleOrder.ServiceFrequency, value: (byte)frequency);
		}
		return false;
	}

	private static void Postfix(ILookup<VehicleServiceFrequency, Vehicle> ____frequencyToVehicles)
	{
		foreach (var vehicle in ____frequencyToVehicles.SelectMany(group => group))
		{
			VehicleSync.SendLifecycleAdded(vehicle);
		}
	}
}

internal static class VehicleOrderButton
{
	internal static bool RunLocally(Vehicle vehicle, VehicleOrder order)
	{
		if (!VehicleOrders.IsGuest)
		{
			return true;
		}
		VehicleOrders.Send(vehicle, order);
		return false;
	}

	internal static List<Vehicle> SelectedIn(FleetWindowPage page)
	{
		var vehicles = new List<Vehicle>();
		var selected = page.Selection.SelectedItems;
		for (int i = 0; i < selected.Count; i++)
		{
			vehicles.Add(selected[i]);
		}
		return vehicles;
	}
}
