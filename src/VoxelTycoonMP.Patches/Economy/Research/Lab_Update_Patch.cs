using HarmonyLib;
using VoxelTycoon.Researches;

namespace VoxelTycoonMP.Patches;

// Лаборатории работают только на хосте.
[HarmonyPatch(typeof(Lab), "Update")]
public static class Lab_Update_Patch
{
	private static bool Prefix()
	{
		var net = ModEntry.Net;
		if (net != null && net.IsActive)
		{
			return net.IsHost;
		}
		return true;
	}
}
