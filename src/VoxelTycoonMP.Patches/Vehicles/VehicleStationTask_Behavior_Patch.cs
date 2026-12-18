using HarmonyLib;
using VoxelTycoon.Tracks.Tasks;

namespace VoxelTycoonMP.Patches;

// Смена поведения на станции помечает расписание изменённым.
[HarmonyPatch(typeof(VehicleStationTask), "Behavior", MethodType.Setter)]
public static class VehicleStationTask_Behavior_Patch
{
	private static void Postfix(VehicleStationTask __instance)
	{
		ScheduleEditDetector.MarkTask(__instance);
	}
}
