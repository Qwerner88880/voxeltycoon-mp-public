using HarmonyLib;
using VoxelTycoon.Game.UI;

namespace VoxelTycoonMP.Patches;

// Вкладка окна шахты не обновляется, пока данные шахты не пришли.
[HarmonyPatch(typeof(MineWindowOverviewTab), "Update")]
public static class MineWindowOverviewTab_Update_Patch
{
	private static bool Prefix(MineWindowOverviewTab __instance)
	{
		return MineWindowOverviewTab_Guard.DataOk(__instance);
	}
}
