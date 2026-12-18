using HarmonyLib;
using VoxelTycoon.Game.UI;

namespace VoxelTycoonMP.Patches;

// При открытии окна шахты клиент запрашивает у хоста её статистику.
[HarmonyPatch(typeof(MineWindow), "Prepare")]
public static class MineWindow_StatsRequest_Patch
{
	private static void Postfix(object __instance)
	{
		StatsWindowRequestHooks.OnBuildingWindow(__instance, "Mine", StatsRequestScope.Mine);
	}
}
