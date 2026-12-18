using System;
using HarmonyLib;
using VoxelTycoon.Buildings;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Окно шахты не открывается, пока данные шахты не пришли: Initialize вкладки
// вызывается из MineWindow.Prepare до всякого OnSelect/Update и сразу читает
// mine.Storage — guard'ы OnSelect/Update открытие окна не закрывают, и при
// Storage == null оно падало NRE прямо на клике.
[HarmonyPatch(typeof(MineWindow), "ShowUnique")]
public static class MineWindow_ShowUnique_Patch
{
	private static bool Prefix(Mine mine, ref MineWindow __result)
	{
		try
		{
			if (mine != null && mine.Storage != null)
			{
				return true;
			}
			MpLog.Dbg("MINE WINDOW: шахта ещё без Storage (данные не пришли) — окно не открываем");
			__result = null;
			return false;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("MineWindow_ShowUnique_Patch.Prefix", swallowed);
			__result = null;
			return false;
		}
	}
}
