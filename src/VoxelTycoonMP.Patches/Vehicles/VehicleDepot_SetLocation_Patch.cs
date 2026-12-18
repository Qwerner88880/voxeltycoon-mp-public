using HarmonyLib;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Patches;

// Пока клиент ставит здание, депо не получает место в списке назначений — его назначит хост.
[HarmonyPatch(typeof(VehicleDepot), "SetLocation")]
public static class VehicleDepot_SetLocation_Patch
{
	private static bool Prefix()
	{
		return !ClientBuildWindowHelper.IsClientBuildWindow();
	}
}
