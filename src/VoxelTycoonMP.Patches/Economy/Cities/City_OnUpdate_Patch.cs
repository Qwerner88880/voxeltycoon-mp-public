using HarmonyLib;
using VoxelTycoon.Cities;

namespace VoxelTycoonMP.Patches;

// Логика города выполняется только на хосте.
[HarmonyPatch(typeof(City), "OnUpdate")]
public static class City_OnUpdate_Patch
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
