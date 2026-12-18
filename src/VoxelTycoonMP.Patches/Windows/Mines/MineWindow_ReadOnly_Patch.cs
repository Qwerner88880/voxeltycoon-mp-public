using System;
using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

[HarmonyPatch(typeof(MineWindow), "Prepare")]
// Prepare, не InitializeFrame: InitializeFrame бежит ДО Initialize(data) — окно ещё без данных
public static class MineWindow_ReadOnly_Patch
{
	// окно шахты чужой компании: переименование запрещено (как у станций/депо/вагонов);
	// само взаимодействие прикрывают сеттер-патчи + квитанции отказа хоста
	private static void Postfix(MineWindow __instance)
	{
		try
		{
			var mine = __instance.Mine;
			var owner = mine.OrNull()?.Company;
			if (ForeignReadOnly.IsForeign(owner))
			{
				ForeignReadOnly.DisableRenameEditing(__instance);
				MpLog.Dbg("READONLY: MineWindow of foreign company — rename disabled");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MineWindow read-only failed: {ex.Message}");
		}
	}
}
