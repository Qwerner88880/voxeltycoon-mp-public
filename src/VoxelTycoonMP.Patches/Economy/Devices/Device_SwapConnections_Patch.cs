using System;
using HarmonyLib;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

[HarmonyPatch(typeof(Device), "SwapConnections", new Type[]
{
	typeof(TrackConnection),
	typeof(TrackConnection)
})]
// Перестановка входов и выходов устройства: клиент шлёт просьбу хосту; владение и права
// (включая отказ для чужой компании) проверяет ProductionControlIntent.CanControl.
public static class Device_SwapConnections_Patch
{
	private static bool Prefix(Device __instance, TrackConnection connection1, TrackConnection connection2)
	{
		try
		{
			switch (ModEntry.DecideClientIntent())
			{
				case ModEntry.ClientIntentDecision.RunOriginal:
					return true;
				case ModEntry.ClientIntentDecision.Block:
					ModEntry.NotifyIntentBlocked();
					return false;
				default:
					ProductionControlIntent.SendSwapConnections(__instance, connection1, connection2);
					return false;
			}
		}
		catch (Exception ex)
		{
			// как в Device_SetIsEnabled/SetRecipe: сбой префикса гасит действие только
			// у клиента — на хосте/офлайне оригинал обязан выполниться
			MpLog.Error($"PREFIX-FAIL DeviceSwapConnections: {ex.Message}");
			var net = ModEntry.Net;
			return net == null || !net.IsActive || net.IsHost;
		}
	}
}
