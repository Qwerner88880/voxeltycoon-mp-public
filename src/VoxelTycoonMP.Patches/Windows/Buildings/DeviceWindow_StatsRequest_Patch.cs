using HarmonyLib;
using VoxelTycoon.Game.UI;

namespace VoxelTycoonMP.Patches;

// При открытии окна устройства клиент запрашивает у хоста его статистику.
[HarmonyPatch(typeof(DeviceWindow), "Prepare")]
public static class DeviceWindow_StatsRequest_Patch
{
	private static void Postfix(object __instance)
	{
		StatsWindowRequestHooks.OnBuildingWindow(__instance, "Device", StatsRequestScope.Device);
	}
}
