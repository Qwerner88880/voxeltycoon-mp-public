using HarmonyLib;
using VoxelTycoon.Cities;

namespace VoxelTycoonMP.Patches;

// Города растут только на хосте.
[HarmonyPatch(typeof(City), "Grow")]
public static class City_Grow_Patch
{
	private static bool Prefix(ref bool __result)
	{
		if (ModEntry.Net == null || !ModEntry.Net.IsActive || ModEntry.Net.IsHost)
		{
			return true;
		}
		__result = false;
		return false;
	}
}
