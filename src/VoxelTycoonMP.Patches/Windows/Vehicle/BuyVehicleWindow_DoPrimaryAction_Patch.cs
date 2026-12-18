using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Покупка машины в депо: клиент не покупает сам, а шлёт хосту состав и депо.
[HarmonyPatch(typeof(BuyVehicleWindow), "DoPrimaryAction")]
public static class BuyVehicleWindow_DoPrimaryAction_Patch
{
	private static readonly Dictionary<Type, PropertyInfo> _depotProps = new();

	private static VehicleDepot ResolveDepot(BuyVehicleWindow window)
	{
		try
		{
			var windowType = window.GetType();
			if (!_depotProps.TryGetValue(windowType, out var depotProperty))
			{
				depotProperty = typeof(VehicleEditorWindow).GetProperty("Depot", BindingFlags.Instance | BindingFlags.NonPublic);
				var current = windowType;
				while (depotProperty == null && current != null && current != typeof(object))
				{
					depotProperty = current.GetProperty("Depot", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
					current = current.BaseType;
				}
				_depotProps[windowType] = depotProperty;
			}
			object depotObj = depotProperty?.GetValue(window, null);
			return depotObj as VehicleDepot;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("BuyVehicleWindow_DoPrimaryAction_Patch.ResolveDepot", swallowed);
			return null;
		}
	}

	private static bool Prefix(BuyVehicleWindow __instance)
	{
		VehicleEditorPrimaryAction.Blocked = false;
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			return true;
		}
		if (!Permissions.Check(Permissions.Vehicles, "mp_act_buy_vehicles"))
		{
			VehicleEditorPrimaryAction.Blocked = true;
			return false;
		}
		try
		{
			var vehicle = __instance.Vehicle;
			var depot = ResolveDepot(__instance);
			if (vehicle == null || depot == null)
			{
				VehicleEditorPrimaryAction.Blocked = true;
				ModEntry.ShowNotification(MpStrings.Get("mp_action_failed_rolled_back"));
				MpLog.Error(
					$"BuyVehicle: захват не удался — vehicle={(vehicle != null ? $"id={vehicle.Id}" : "null")}, "
						+ $"depot={(depot != null ? depot.Position.ToString() : "null (окно без привязки депо)")} — действие "
						+ "заблокировано, окно оставлено открытым (клиент)");
				return false;
			}
			var draft = VehicleSync.CaptureVehicle(vehicle);
			if (draft == null)
			{
				VehicleEditorPrimaryAction.Blocked = true;
				ModEntry.ShowNotification(MpStrings.Get("mp_action_failed_rolled_back"));
				return false;
			}
			MpLog.Info($"Action: buy vehicle in depot (draft id={draft.Id}, consist={draft.Consist?.Length ?? 0}) -> host");
			var intent = new NetMessage
			{
				Type = MsgType.VehiclePurchaseIntent,
				DepotRef = BuildCapture.RefOf(depot),
				Vehicle = draft
			};
			if (!SessionController.CanSubmitCommands)
			{
				VehicleEditorPrimaryAction.Blocked = true;
				ModEntry.NotifyIntentBlocked();
				return false;
			}
			net.SendToHost(MpJson.Serialize(intent));
		}
		catch (Exception ex)
		{
			VehicleEditorPrimaryAction.Blocked = true;
			MpLog.Error($"BuyVehicleWindow_DoPrimaryAction_Patch failed: {ex}");
			ModEntry.ShowNotification(MpStrings.Get("mp_action_failed_rolled_back"));
		}
		return false;
	}
}
