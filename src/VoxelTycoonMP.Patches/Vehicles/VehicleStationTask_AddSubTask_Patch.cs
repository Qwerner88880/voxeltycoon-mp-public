using HarmonyLib;
using VoxelTycoon.Tracks.Tasks;

namespace VoxelTycoonMP.Patches;

// Добавленное игроком задание на остановке помечает расписание изменённым.
[HarmonyPatch(typeof(VehicleStationTask), nameof(VehicleStationTask.AddSubTask))]
public static class VehicleStationTask_AddSubTask_Patch
{
	private static void Postfix(VehicleStationTask __instance)
	{
		ScheduleEditDetector.MarkTask(__instance);
	}
}
