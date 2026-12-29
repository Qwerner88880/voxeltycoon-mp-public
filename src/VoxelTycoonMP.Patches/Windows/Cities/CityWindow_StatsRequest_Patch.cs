using HarmonyLib;
using VoxelTycoon.Game.UI;

namespace VoxelTycoonMP.Patches;

// При открытии окна города клиент запрашивает у хоста свежую статистику города.
[HarmonyPatch(typeof(CityWindow), "OnShow")]
public static class CityWindow_StatsRequest_Patch
{
	private static void Postfix(CityWindow __instance)
	{
		StatsWindowRequestHooks.OnCityWindow(__instance);
	}
}
