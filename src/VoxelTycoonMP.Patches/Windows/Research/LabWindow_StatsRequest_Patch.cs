using HarmonyLib;
using VoxelTycoon.Game.UI;

namespace VoxelTycoonMP.Patches;

// При открытии окна лаборатории клиент запрашивает у хоста её статистику.
[HarmonyPatch(typeof(LabWindow), "Prepare")]
public static class LabWindow_StatsRequest_Patch
{
	private static void Postfix(object __instance)
	{
		StatsWindowRequestHooks.OnBuildingWindow(__instance, "Lab", StatsRequestScope.Lab);
	}
}
