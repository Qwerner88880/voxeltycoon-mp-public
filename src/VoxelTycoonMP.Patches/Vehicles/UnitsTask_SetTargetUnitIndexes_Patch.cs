using HarmonyLib;
using VoxelTycoon.Tracks.Tasks;

namespace VoxelTycoonMP.Patches;

// Смена выбранных вагонов в подзадаче помечает расписание изменённым.
[HarmonyPatch(typeof(UnitsTask), "SetTargetUnitIndexes")]
public static class UnitsTask_SetTargetUnitIndexes_Patch
{
	private static void Postfix(UnitsTask __instance)
	{
		ScheduleEditDetector.MarkTask(__instance);
	}
}
