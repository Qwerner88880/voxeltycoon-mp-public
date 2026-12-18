using HarmonyLib;
using VoxelTycoon.Tracks.Roads;

namespace VoxelTycoonMP.Patches;

// Допустимую скорость автомобилей считает только хост.
[HarmonyPatch(typeof(Car), "InvalidateAllowedVelocity")]
public static class Car_InvalidateAllowedVelocity_Patch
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
