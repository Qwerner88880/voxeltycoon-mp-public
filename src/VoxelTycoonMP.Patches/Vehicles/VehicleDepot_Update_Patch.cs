using System;
using HarmonyLib;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Депо выпускает машины только на хосте; сломанный выезд перед выпуском чинится.
[HarmonyPatch(typeof(VehicleDepot), "Update")]
public static class VehicleDepot_Update_Patch
{
	private static bool Prefix(VehicleDepot __instance)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive)
		{
			return true;
		}
		if (!net.IsHost)
		{
			return false;
		}
		try
		{
			if (!__instance.VehiclesPending)
			{
				return true;
			}
			if (!TrackSync.IsSaneConnection(__instance.SpawnConnection))
			{
				MpLog.Dbg($"Depot {__instance.Id}: spawn connection is DEAD, repairing before release");
				if (!TrackSync.RepairDepot(__instance))
				{
					return false;
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"VehicleDepot_Update_Patch guard failed: {ex.Message}");
			// гард не смог убедиться в живости связи: выпускать нельзя (false),
			// Update придёт снова на следующем кадре
			return false;
		}
		return true;
	}
}
