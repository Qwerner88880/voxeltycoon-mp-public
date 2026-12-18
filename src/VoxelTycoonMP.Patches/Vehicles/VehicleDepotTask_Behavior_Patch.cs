using HarmonyLib;
using VoxelTycoon.Tracks.Tasks;

namespace VoxelTycoonMP.Patches;

// Смена поведения в задаче депо помечает расписание изменённым.
[HarmonyPatch(typeof(VehicleDepotTask), "Behavior", MethodType.Setter)]
public static class VehicleDepotTask_Behavior_Patch
{
	private static void Postfix(VehicleDepotTask __instance)
	{
		ScheduleEditDetector.MarkTask(__instance);
	}
}
