using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Game.UI.FleetWindowContent;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// В списке транспорта при включённом фильтре «только мои» скрыты машины других компаний.
[HarmonyPatch(typeof(FleetWindowPage), "ResetRows")]
public static class FleetWindowPage_OwnFilter_Patch
{
	// ResetRows дергается на каждую смену вкладки/сортировки/фильтра — кэшируем, как соседние патчи.
	private static readonly FieldInfo VehiclesField = typeof(FleetWindowPage).GetField("_vehicles",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static void Postfix(FleetWindowPage __instance)
	{
		try
		{
			if (ForeignReadOnly.Active
				&& ForeignReadOnly.OnlyMine
				&& Company.Current != null
				&& VehiclesField?.GetValue(__instance) is List<Vehicle> vehicles)
			{
				int hidden = vehicles.RemoveAll(v => v != null && v.Company != null && v.Company != Company.Current);
				if (hidden > 0)
				{
					__instance.Selection.RefreshItems();
					__instance.Rows.RefreshItems(false);
					MpLog.Dbg($"FLEET-FILTER: hid {hidden} foreign vehicle(s)");
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"FleetWindow filter failed: {ex.Message}");
		}
	}
}
