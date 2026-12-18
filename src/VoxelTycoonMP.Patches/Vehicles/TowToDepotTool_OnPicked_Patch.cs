using System;
using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Эвакуация машины в депо: клиент шлёт просьбу хосту.
[HarmonyPatch(typeof(TowToDepotTool), "OnPicked")]
public static class TowToDepotTool_OnPicked_Patch
{
	private static bool Prefix(Vehicle vehicle, VehicleDepot depot)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive)
			{
				return true;
			}
			if (net.IsHost)
			{
				return true;
			}
			if (!SessionController.CanSubmitCommands)
			{
				ModEntry.NotifyIntentBlocked();
				return false;
			}
			net.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.VehicleTowIntent,
				VehicleId = vehicle.Id,
				DepotRef = BuildCapture.RefOf(depot)
			}));
			MpLog.Info($"TOW intent: vehicle {vehicle.Id} -> depot (sent to host)");
			return false;
		}
		catch (Exception ex)
		{
			MpLog.Error($"TowToDeptTool patch failed: {ex.Message}");
			return false;
		}
	}
}
