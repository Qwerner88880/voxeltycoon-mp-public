using System;
using HarmonyLib;
using VoxelTycoon.Tracks.Tasks;

using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Смена состояния погрузки или разгрузки: состояние машины нужно разослать.
[HarmonyPatch(typeof(TransferTask), "State", MethodType.Setter)]
public static class TransferTask_State_Setter_Patch
{
	private static void Postfix(TransferTask __instance)
	{
		try
		{
			TaskStateSync.MarkVehicleDirty(__instance?.Vehicle);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"TransferTask_State_Setter_Patch.Postfix: TaskStateSync.MarkVehicleDirty failed: {ex.Message}");
		}
	}
}
