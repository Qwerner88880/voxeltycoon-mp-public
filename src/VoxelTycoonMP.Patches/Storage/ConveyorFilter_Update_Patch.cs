using HarmonyLib;
using VoxelTycoon.Buildings;

namespace VoxelTycoonMP.Patches;

// Конвейерные фильтры работают только на хосте.
[HarmonyPatch(typeof(ConveyorFilter), "Update")]
public static class ConveyorFilter_Update_Patch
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
