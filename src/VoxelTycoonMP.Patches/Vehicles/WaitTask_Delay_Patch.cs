using HarmonyLib;
using VoxelTycoon.Tracks.Tasks;

namespace VoxelTycoonMP.Patches;

// Смена времени ожидания помечает расписание изменённым.
[HarmonyPatch(typeof(WaitTask), "Delay", MethodType.Setter)]
public static class WaitTask_Delay_Patch
{
	private static void Postfix(WaitTask __instance)
	{
		ScheduleEditDetector.MarkTask(__instance);
	}
}
