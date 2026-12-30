using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Включение и выключение устройства: клиент шлёт просьбу хосту; чужое устройство — отказ.
[HarmonyPatch(typeof(Device), "set_IsEnabled")]
public static class Device_SetIsEnabled_Patch
{
	private static bool Prefix(Device __instance, bool value)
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
					if (CompanyRegistry.IsSeparate
						&& __instance.Company != null
						&& Company.Current != null
						&& __instance.Company != Company.Current)
					{
						ModEntry.ShowNotification(MpStrings.Get("mp_foreign_object_denied"));
						return false;
					}
					if (!Permissions.Check(Permissions.Buildings, "mp_act_build_buildings"))
					{
						return false;
					}
					DeviceIntents.SendDeviceEnabledIntent(__instance, value);
					return false;
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"PREFIX-FAIL DeviceSetIsEnabled: {ex.Message}");
			var net = ModEntry.Net;
			return net == null || !net.IsActive || net.IsHost;
		}
	}
}
