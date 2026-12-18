using HarmonyLib;
using VoxelTycoon.Tracks.Rails;

namespace VoxelTycoonMP.Patches;

// Снос сигнала идёт через SignalSync.
[HarmonyPatch(typeof(RailSignal), "Remove")]
public static class RailSignal_Remove_Patch
{
	private static bool Prefix(RailSignal __instance)
	{
		return SignalSync.RemovePrefix(__instance);
	}
}
