using HarmonyLib;
using VoxelTycoon.Tracks.Tasks;

namespace VoxelTycoonMP.Patches;

// Смена режима погрузки помечает расписание изменённым.
[HarmonyPatch(typeof(TransferTask), "LoadMode", MethodType.Setter)]
public static class TransferTask_LoadMode_Patch
{
	private static void Postfix(TransferTask __instance)
	{
		ScheduleEditDetector.MarkTask(__instance);
	}
}
