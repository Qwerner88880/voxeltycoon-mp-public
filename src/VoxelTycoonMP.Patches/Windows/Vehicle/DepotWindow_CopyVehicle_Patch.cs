using System;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Копирование машины в депо: чужую копировать нельзя; клиент шлёт покупку копии хосту.
[HarmonyPatch(typeof(DepotWindow), "CopyVehicle")]
public static class DepotWindow_CopyVehicle_Patch
{
	private static readonly PropertyInfo LocationProperty = typeof(DepotWindow).GetProperty("Location",
		BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

	private static bool Prefix(Vehicle original, DepotWindow __instance)
	{
		try
		{
			if (CompanyRegistry.IsSeparate
				&& Company.Current != null
				&& original != null
				&& original.Company != null
				&& original.Company != Company.Current)
			{
				ModEntry.ShowNotification(MpStrings.Get("mp_copy_foreign_denied"));
				return false;
			}
		}
		catch (Exception ex)
		{
			// Проверить владение не удалось — блокируем копирование (fail-closed):
			// продолжить значило бы пропустить гейт и разрешить копию чужой машины.
			MpLog.Error($"DepotWindow.CopyVehicle ownership check failed, copy blocked: {ex}");
			ModEntry.ShowNotification(MpStrings.Get("mp_action_failed_rolled_back"));
			return false;
		}
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			return true;
		}
		if (!Permissions.Check(Permissions.Vehicles, "mp_act_copy_vehicles"))
		{
			return false;
		}
		try
		{
			var location = original != null ? LocationProperty?.GetValue(__instance, null) as VehicleDepotLocation : null;
			if (location == null)
			{
				ModEntry.ShowNotification(MpStrings.Get("mp_action_failed_rolled_back"));
				return false;
			}
			var depot = location.Depot;
			if (depot == null)
			{
				ModEntry.ShowNotification(MpStrings.Get("mp_action_failed_rolled_back"));
				return false;
			}
			var draft = VehicleSync.CaptureVehicle(original);
			if (draft == null || draft.Consist == null || draft.Consist.Length == 0)
			{
				ModEntry.ShowNotification(MpStrings.Get("mp_action_failed_rolled_back"));
				return false;
			}
			draft.Id = 0;
			draft.Name = null;
			MpLog.Info($"Action: copy vehicle {original.Id} in depot -> host");
			var intent = new NetMessage
			{
				Type = MsgType.VehiclePurchaseIntent,
				DepotRef = BuildCapture.RefOf(depot),
				Vehicle = draft,
				VehicleId = original.Id
			};
			if (!SessionController.CanSubmitCommands)
			{
				ModEntry.NotifyIntentBlocked();
				return false;
			}
			net.SendToHost(MpJson.Serialize(intent));
		}
		catch (Exception ex)
		{
			MpLog.Error($"DepotWindow.CopyVehicle patch failed: {ex}");
			ModEntry.ShowNotification(MpStrings.Get("mp_action_failed_rolled_back"));
		}
		return false;
	}
}
