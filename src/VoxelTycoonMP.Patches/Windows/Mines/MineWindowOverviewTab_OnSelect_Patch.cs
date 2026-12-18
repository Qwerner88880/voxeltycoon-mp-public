using HarmonyLib;
using VoxelTycoon.Game.UI;

namespace VoxelTycoonMP.Patches;

// Вкладка окна шахты не открывается, пока данные шахты не пришли.
[HarmonyPatch(typeof(MineWindowOverviewTab), "OnSelect")]
public static class MineWindowOverviewTab_OnSelect_Patch
{
	private static bool Prefix(MineWindowOverviewTab __instance)
	{
		return MineWindowOverviewTab_Guard.DataOk(__instance);
	}
}
