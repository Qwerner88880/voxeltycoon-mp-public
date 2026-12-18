using HarmonyLib;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Patches;

// Удаление задачи помечает расписание изменённым.
[HarmonyPatch(typeof(VehicleSchedule), "RemoveTask")]
public static class VehicleSchedule_RemoveTask_Patch
{
	private static void Postfix(VehicleSchedule __instance)
	{
		ScheduleEditDetector.Mark(__instance);
	}
}
