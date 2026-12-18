using System;
using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Ошибка при открытии окна шахты попадает в лог мода.
[HarmonyPatch(typeof(MineWindow), "Prepare")]
public static class MineWindow_Prepare_Patch
{
	private static Exception Finalizer(Exception __exception)
	{
		if (__exception != null)
		{
			MpLog.Error($"MineWindow.Prepare: {__exception.GetType().Name} — {__exception.Message}");
		}
		// глотание оставляло пустое окно вместо ошибки — пробрасываем
		return __exception;
	}
}
