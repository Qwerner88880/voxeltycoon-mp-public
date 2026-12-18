using HarmonyLib;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Patches;

// Смена порядка обхода помечает расписание изменённым.
[HarmonyPatch(typeof(VehicleSchedule), "set_TraverseOrder")]
public static class VehicleSchedule_TraverseOrder_Patch
{
	private static void Postfix(VehicleSchedule __instance)
	{
		ScheduleEditDetector.Mark(__instance);
	}
}
