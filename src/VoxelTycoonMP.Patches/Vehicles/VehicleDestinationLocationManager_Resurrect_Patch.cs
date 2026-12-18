using HarmonyLib;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Patches;

// Пока клиент ставит здание, старое место назначения не восстанавливается.
[HarmonyPatch(typeof(VehicleDestinationLocationManager), "Resurrect")]
public static class VehicleDestinationLocationManager_Resurrect_Patch
{
	private static bool Prefix()
	{
		return !ClientBuildWindowHelper.IsClientBuildWindow();
	}
}
