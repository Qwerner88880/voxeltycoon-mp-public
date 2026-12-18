using System;
using HarmonyLib;
using VoxelTycoon.Tracks;

using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Автозамена машины на хосте идёт за счёт компании — владельца машины.
[HarmonyPatch(typeof(VehicleReplacementRecipe), "Replace")]
public static class VehicleReplacementRecipe_Replace_Patch
{
	private static void Prefix(Vehicle vehicle, ref IDisposable __state)
	{
		try
		{
			__state = ScopedCompany.Push(vehicle.OrNull()?.Company);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"VehicleReplacementRecipe_Replace_Patch.Prefix: ScopedCompany.Push failed: {ex.Message}");
		}
	}

	// Finalizer, а не Postfix: postfix пропускается при исключении в оригинале —
	// scope компании оставался активным до конца процесса
	private static void Finalizer(Exception __exception, IDisposable __state)
	{
		try
		{
			__state?.Dispose();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"VehicleReplacementRecipe_Replace_Patch.Finalizer: __state.Dispose failed: {ex.Message}");
		}
	}
}
