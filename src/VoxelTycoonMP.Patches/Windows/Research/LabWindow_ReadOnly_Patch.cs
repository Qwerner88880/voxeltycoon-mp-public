using System;
using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

[HarmonyPatch(typeof(LabWindow), "Prepare")]
// Prepare, не InitializeFrame: InitializeFrame бежит ДО Initialize(data) — окно ещё без данных
public static class LabWindow_ReadOnly_Patch
{
	// окно лаборатории чужой компании: переименование запрещено (как у станций/депо/вагонов);
	// само взаимодействие прикрывают сеттер-патчи + квитанции отказа хоста
	private static void Postfix(LabWindow __instance)
	{
		try
		{
			var lab = __instance.Lab;
			var owner = lab.OrNull()?.Company;
			if (ForeignReadOnly.IsForeign(owner))
			{
				ForeignReadOnly.DisableRenameEditing(__instance);
				MpLog.Dbg("READONLY: LabWindow of foreign company — rename disabled");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"LabWindow read-only failed: {ex.Message}");
		}
	}
}
