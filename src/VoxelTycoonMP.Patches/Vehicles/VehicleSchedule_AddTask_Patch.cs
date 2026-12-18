using HarmonyLib;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Patches;

// Добавление задачи помечает расписание изменённым.
[HarmonyPatch(typeof(VehicleSchedule), "AddTask")]
public static class VehicleSchedule_AddTask_Patch
{
	private static void Postfix(VehicleSchedule __instance)
	{
		ScheduleEditDetector.Mark(__instance);
	}
}
