using HarmonyLib;
using VoxelTycoon.Tracks.Tasks;

namespace VoxelTycoonMP.Patches;

// Удаление задания с остановки помечает расписание изменённым.
[HarmonyPatch(typeof(VehicleStationTask), nameof(VehicleStationTask.RemoveSubTask))]
public static class VehicleStationTask_RemoveSubTask_Patch
{
	private static void Postfix(VehicleStationTask __instance)
	{
		ScheduleEditDetector.MarkTask(__instance);
	}
}
