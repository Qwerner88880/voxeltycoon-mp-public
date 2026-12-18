using HarmonyLib;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Patches;

// Очистка расписания помечает его изменённым.
[HarmonyPatch(typeof(VehicleSchedule), "Clean")]
public static class VehicleSchedule_Clean_Patch
{
	private static void Postfix(VehicleSchedule __instance)
	{
		ScheduleEditDetector.Mark(__instance);
	}
}
