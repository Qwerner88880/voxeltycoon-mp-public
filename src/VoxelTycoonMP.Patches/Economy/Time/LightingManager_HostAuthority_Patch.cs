using HarmonyLib;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Новое в обновлении 25.12: LightingManager.Hour/HoldTime меняются и из HUD-кольца.
// В MP время суток задаёт хост; клиенту локальные правки запрещены, а хост присылает
// свои значения в TimeSync (TimeSyncState.ApplyLightingFromHost).
[HarmonyPatch(typeof(LightingManager), "SetTimeOfDay", new[] { typeof(float), typeof(bool) })]
public static class LightingManager_SetTimeOfDay_Patch
{
	private static bool Prefix()
	{
		var net = ModEntry.Net;
		return net == null || !net.IsActive || net.IsHost || TimeSyncState.ApplyingFromNetwork;
	}
}

[HarmonyPatch(typeof(LightingManager), nameof(LightingManager.HoldTime), MethodType.Setter)]
public static class LightingManager_HoldTime_Patch
{
	private static bool Prefix()
	{
		var net = ModEntry.Net;
		return net == null || !net.IsActive || net.IsHost || TimeSyncState.ApplyingFromNetwork;
	}
}
