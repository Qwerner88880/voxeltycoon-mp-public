using System;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Researches;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Шапка лаборатории (окно лаборатории и пункт списка лабораторий в дереве
// исследований) читает GetCompletedDays/IsCompleted без контекста лаборатории:
// научные геттеры резолвят «чья наука спрашивается» по компании ЗРИТЕЛЯ
// (ResearchCompanyHelper), и в separate окно чужой лаборатории показывало
// «X/N дней» по компании зрителя. Scope компании-владельца на время Invalidate
// (все обращения к менеджеру исследований шапки — внутри него) заставляет
// геттеры отвечать по владельцу — тот же приём, что у лабораторных вызовов
// на хосте (Lab_InvalidateState_Patch).
[HarmonyPatch(typeof(LabWindowOverviewTabHeader), "Invalidate")]
public static class LabWindowOverviewTabHeader_Invalidate_Patch
{
	private static FieldInfo _labField;

	// поиск поля делается один раз, даже если он ничего не нашёл (поле переименовано обновлением игры)
	private static bool _labFieldResolved;

	private static void Prefix(LabWindowOverviewTabHeader __instance, ref IDisposable __state)
	{
		try
		{
			if (!_labFieldResolved)
			{
				_labField = AccessTools.Field(typeof(LabWindowOverviewTabHeader), "_lab");
				_labFieldResolved = true;
			}
			__state = ScopedCompany.Push((_labField?.GetValue(__instance) as Lab)?.Company);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"LabWindowOverviewTabHeader_Invalidate_Patch.Prefix failed: {ex.Message}");
		}
	}

	// Finalizer, а не Postfix: postfix пропускается при исключении в оригинале —
	// scope компании оставался активным до конца процесса (Invalidate вызывается
	// покадрово из Update для каждой открытой шапки)
	private static void Finalizer(Exception __exception, IDisposable __state)
	{
		try
		{
			__state?.Dispose();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"LabWindowOverviewTabHeader_Invalidate_Patch.Finalizer: __state.Dispose failed: {ex.Message}");
		}
	}
}
