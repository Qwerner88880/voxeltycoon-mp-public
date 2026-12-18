using HarmonyLib;
using VoxelTycoon.Game.UI;

namespace VoxelTycoonMP.Patches;

// При открытии окна склада клиент запрашивает у хоста его статистику.
[HarmonyPatch(typeof(WarehouseWindow), "Prepare")]
public static class WarehouseWindow_StatsRequest_Patch
{
	private static void Postfix(object __instance)
	{
		StatsWindowRequestHooks.OnBuildingWindow(__instance, "Warehouse", StatsRequestScope.Warehouse);
	}
}
