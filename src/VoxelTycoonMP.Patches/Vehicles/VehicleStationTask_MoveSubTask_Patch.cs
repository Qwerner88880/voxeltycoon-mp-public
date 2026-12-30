using HarmonyLib;
using VoxelTycoon.Tracks.Tasks;

namespace VoxelTycoonMP.Patches;

// Перетаскивание заданий на остановке помечает расписание изменённым.
[HarmonyPatch(typeof(VehicleStationTask), nameof(VehicleStationTask.MoveSubTask))]
public static class VehicleStationTask_MoveSubTask_Patch
{
	private static void Postfix(VehicleStationTask __instance)
	{
		ScheduleEditDetector.MarkTask(__instance);
	}
}
