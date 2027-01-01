using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Recipes;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Смена рецепта устройства: клиент шлёт просьбу хосту; чужое устройство — отказ.
[HarmonyPatch(typeof(Device), "set_Recipe")]
public static class Device_SetRecipe_Patch
{
	private static bool Prefix(Device __instance, Recipe value)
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
					DeviceIntents.SendDeviceRecipeIntent(__instance, value);
					return false;
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"PREFIX-FAIL DeviceSetRecipe: {ex.Message}");
			var net = ModEntry.Net;
			return net == null || !net.IsActive || net.IsHost;
		}
	}
}
