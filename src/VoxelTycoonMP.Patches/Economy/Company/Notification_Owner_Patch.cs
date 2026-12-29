using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Notifications;
using VoxelTycoon.Tracks;
using VoxelTycoon.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// «Машина потерялась», «не приносит прибыли», «разбилась», «нет депо» — только владельцу
// машины: игра показывала их каждому игроку про все машины мира. Автозамену ведёт только
// хост, поэтому и сообщение о её завершении — ему.
[HarmonyPatch(typeof(NotificationManager), "Push", new[]
{
	typeof(NotificationPriority), typeof(string), typeof(string), typeof(INotificationAction), typeof(FontIcon?)
})]
public static class NotificationManager_Push_Owner_Patch
{
	private static bool Prefix(INotificationAction action)
	{
		if (!CompanyRegistry.IsSeparate)
		{
			return true;
		}
		if (action is GoToVehicleNotificationAction vehicleAction)
		{
			return !OwnCompany.IsForeign(vehicleAction.Vehicle.OrNull()?.Company);
		}
		return action is not VehicleReplacementCompletedNotificationAction
			|| !OwnCompany.IsForeign(CompanyRegistry.GameCompany(CompanyRegistry.MainRecord));
	}
}

// Предупреждение об износе показывается не чаще раза в семь минут: чужая машина не должна
// занимать очередь своей.
[HarmonyPatch(typeof(VehicleMaintenanceManager), "TryPushExcessiveWearNotification")]
public static class VehicleMaintenanceManager_ExcessiveWear_Owner_Patch
{
	private static bool Prefix(Vehicle vehicle)
	{
		return !OwnCompany.IsForeign(vehicle.OrNull()?.Company);
	}
}

// Предупреждения о долгах и банкротстве — только своей компании.
[HarmonyPatch(typeof(Company), "ShowNotification")]
public static class Company_ShowNotification_Owner_Patch
{
	private static bool Prefix(Company __instance)
	{
		return !OwnCompany.IsForeign(__instance);
	}
}
