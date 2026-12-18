using System;
using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

[HarmonyPatch(typeof(WarehouseWindow), "Prepare")]
// Prepare, не InitializeFrame: InitializeFrame бежит ДО Initialize(data) — окно ещё без данных
public static class WarehouseWindow_ReadOnly_Patch
{
	// окно склада чужой компании: переименование запрещено (как у станций/депо/вагонов);
	// само взаимодействие прикрывают сеттер-патчи + квитанции отказа хоста
	private static void Postfix(WarehouseWindow __instance)
	{
		try
		{
			var warehouse = __instance.Warehouse;
			var owner = warehouse.OrNull()?.Company;
			if (ForeignReadOnly.IsForeign(owner))
			{
				ForeignReadOnly.DisableRenameEditing(__instance);
				MpLog.Dbg("READONLY: WarehouseWindow of foreign company — rename disabled");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"WarehouseWindow read-only failed: {ex.Message}");
		}
	}
}
