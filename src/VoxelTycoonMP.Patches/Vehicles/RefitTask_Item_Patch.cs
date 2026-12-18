using HarmonyLib;
using VoxelTycoon.Tracks.Tasks;

namespace VoxelTycoonMP.Patches;

// Смена груза в задаче переоборудования помечает расписание изменённым.
[HarmonyPatch(typeof(RefitTask), "Item", MethodType.Setter)]
public static class RefitTask_Item_Patch
{
	private static void Postfix(RefitTask __instance)
	{
		ScheduleEditDetector.MarkTask(__instance);
	}
}
