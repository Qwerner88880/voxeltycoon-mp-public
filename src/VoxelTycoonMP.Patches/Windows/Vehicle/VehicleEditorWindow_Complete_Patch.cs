using System;
using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Закрытие редактора состава на клиенте без локального списания денег: платит хост по присланной команде.
[HarmonyPatch(typeof(VehicleEditorWindow), "Complete")]
public static class VehicleEditorWindow_Complete_Patch
{
	private static bool Prefix(VehicleEditorWindow __instance)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			// хост: правку чужой машины окном игры не применять
			if (EditVehicleWindow_DoPrimaryAction_Patch.ForeignVehicleBlocked(__instance))
			{
				ModEntry.ShowNotification(MpStrings.Get("mp_foreign_object_denied"));
				return false;
			}
			return true;
		}
		try
		{
			if (VehicleEditorPrimaryAction.Blocked)
			{
				VehicleEditorPrimaryAction.Blocked = false;
				MpLog.Info("VehicleEditorWindow.Complete: действие заблокировано — окно оставлено открытым (без списания)");
				return false;
			}
			MpLog.Info("VehicleEditorWindow.Complete: клиент — закрытие без локального списания (платит хост по интенту)");
			__instance.Close();
		}
		catch (Exception ex)
		{
			MpLog.Error($"VehicleEditorWindow.Complete(client) failed: {ex.Message}");
		}
		return false;
	}
}
