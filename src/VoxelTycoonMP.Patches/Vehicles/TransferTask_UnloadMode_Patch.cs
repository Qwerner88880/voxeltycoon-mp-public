using HarmonyLib;
using VoxelTycoon.Tracks.Tasks;

namespace VoxelTycoonMP.Patches;

// Смена режима разгрузки помечает расписание изменённым.
[HarmonyPatch(typeof(TransferTask), "UnloadMode", MethodType.Setter)]
public static class TransferTask_UnloadMode_Patch
{
	private static void Postfix(TransferTask __instance)
	{
		ScheduleEditDetector.MarkTask(__instance);
	}
}
