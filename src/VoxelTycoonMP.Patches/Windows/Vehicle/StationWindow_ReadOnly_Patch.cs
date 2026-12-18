using System;
using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

[HarmonyPatch(typeof(StationWindow), "Prepare")]
// Prepare, не InitializeFrame: InitializeFrame бежит ДО Initialize(data) — окно ещё без данных
public static class StationWindow_ReadOnly_Patch
{
	private static void Postfix(StationWindow __instance)
	{
		try
		{
			var owner = __instance.Location?.VehicleStation.OrNull()?.Company;
			if (ForeignReadOnly.IsForeign(owner))
			{
				ForeignReadOnly.DisableRenameEditing(__instance);
				MpLog.Dbg("READONLY: station window of foreign company — rename disabled");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"StationWindow read-only failed: {ex.Message}");
		}
	}
}
