using HarmonyLib;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Patches;

// Пока клиент ставит здание, станция не получает место в списке назначений — его назначит хост.
[HarmonyPatch(typeof(VehicleStation), "SetLocation")]
public static class VehicleStation_SetLocation_Patch
{
	private static bool Prefix()
	{
		return !ClientBuildWindowHelper.IsClientBuildWindow();
	}
}
