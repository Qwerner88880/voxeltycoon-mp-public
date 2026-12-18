using HarmonyLib;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Patches;

// Перестановка задач помечает расписание изменённым.
[HarmonyPatch(typeof(VehicleSchedule), "MoveTask")]
public static class VehicleSchedule_MoveTask_Patch
{
	private static void Postfix(VehicleSchedule __instance)
	{
		ScheduleEditDetector.Mark(__instance);
	}
}
