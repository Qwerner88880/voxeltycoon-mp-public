using System;
using HarmonyLib;
using VoxelTycoon.Tracks;

using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Машина перешла к другой задаче: состояние машины нужно разослать.
[HarmonyPatch(typeof(VehicleSchedule), "CurrentTask", MethodType.Setter)]
public static class VehicleSchedule_CurrentTask_Setter_Patch
{
	private static void Postfix(VehicleSchedule __instance)
	{
		try
		{
			TaskStateSync.MarkVehicleDirty(__instance?.Vehicle);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"VehicleSchedule_CurrentTask_Setter_Patch.Postfix: TaskStateSync.MarkVehicleDirty failed: {ex.Message}");
		}
	}
}
