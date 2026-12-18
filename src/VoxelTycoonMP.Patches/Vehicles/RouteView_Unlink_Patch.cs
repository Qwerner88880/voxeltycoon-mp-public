using System;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Отвязать машину от маршрута: клиент шлёт просьбу хосту.
[HarmonyPatch(typeof(VehicleWindowScheduleTabRouteView), "Unlink")]
public static class RouteView_Unlink_Patch
{
	private static bool Prefix(VehicleWindowScheduleTabRouteView __instance)
	{
		var net = ModEntry.Net;
		// Applying-гарда не нужно: в отличие от сеттеров Lab.Research/RegionManager,
		// этот UI-метод вызывается только кликом кнопки — применение интента у хоста
		// зовёт route.Unset(vehicle) напрямую (EconomyIntents.ApplyUnlink)
		if (net == null || !net.IsActive || net.IsHost)
		{
			return true;
		}
		try
		{
			object vehicleObj = __instance.GetType()
				.GetField("_vehicle", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(__instance);
			var vehicle = vehicleObj as Vehicle;
			if (vehicle == null)
			{
				// рефлексия не достала машину: клик не выполняется — хотя бы в лог, не молча
				MpLog.Error("Unlink patch: _vehicle not found");
				return false;
			}
			// не Ready (реконнект) → блок без интента, как в TowToDepotTool/StorageNetworkManager
			if (!SessionController.CanSubmitCommands)
			{
				ModEntry.NotifyIntentBlocked();
				return false;
			}
			EconomyIntents.SendUnlink(vehicle);
		}
		catch (Exception ex)
		{
			MpLog.Error($"Unlink patch failed: {ex}");
		}
		return false;
	}
}
