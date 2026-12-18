using System;
using HarmonyLib;
using VoxelTycoon.Tracks.Tasks;

using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Машина перешла к другой подзадаче: состояние машины нужно разослать.
[HarmonyPatch(typeof(VehicleStationTask), "CurrentSubTask", MethodType.Setter)]
public static class VehicleStationTask_CurrentSubTask_Setter_Patch
{
	private static void Postfix(VehicleStationTask __instance)
	{
		try
		{
			TaskStateSync.MarkVehicleDirty(__instance?.Vehicle);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"VehicleStationTask_CurrentSubTask_Setter_Patch.Postfix: TaskStateSync.MarkVehicleDirty failed: {ex.Message}");
		}
	}
}
