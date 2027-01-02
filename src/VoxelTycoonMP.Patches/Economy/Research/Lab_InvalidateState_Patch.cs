using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Researches;

using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Лаборатория на хосте работает от имени компании-владельца: исследование засчитывается ей, а не компании хоста.
[HarmonyPatch(typeof(Lab), "InvalidateState")]
public static class Lab_InvalidateState_Patch
{
	internal static Company LastCompletingLabOwner { get => World.Current.LabOwner; set => World.Current.LabOwner = value; }

	private static void Prefix(Lab __instance, ref IDisposable __state)
	{
		try
		{
			__state = ScopedCompany.Push(__instance.Company);
			LastCompletingLabOwner = __instance.Company;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"Lab_InvalidateState_Patch.Prefix failed: {ex.Message}");
		}
	}

	// Finalizer, а не Postfix: postfix пропускается при исключении в оригинале —
	// scope компании оставался активным до конца процесса (InvalidateState
	// вызывается покадрово для каждой лаборатории на хосте)
	private static void Finalizer(Exception __exception, IDisposable __state)
	{
		try
		{
			__state?.Dispose();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"Lab_InvalidateState_Patch.Finalizer: __state.Dispose failed: {ex.Message}");
		}
	}

	// компания прошлого мира держала в памяти весь этот мир
	private sealed class State
	{
		internal Company LabOwner;
	}

	private static readonly WorldData<State> World = new();
}
