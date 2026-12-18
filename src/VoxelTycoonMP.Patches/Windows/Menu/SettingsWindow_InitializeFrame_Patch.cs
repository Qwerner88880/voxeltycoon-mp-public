using System;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Добавляет вкладку «Мультиплеер» в окно настроек игры.
[HarmonyPatch(typeof(SettingsWindow), "InitializeFrame")]
public static class SettingsWindow_InitializeFrame_Patch
{
	private static readonly MethodInfo AddPageMethod = AccessTools.Method(typeof(SettingsWindow),
		"AddPage", new Type[] { typeof(string) }, null);

	private static void Postfix(SettingsWindow __instance)
	{
		try
		{
			if (AddPageMethod == null)
			{
				MpLog.Error("SettingsWindow.AddPage not found — вкладка мультиплеера недоступна");
				return;
			}
			object page = AddPageMethod.Invoke(__instance, new object[] { MpStrings.Get("mp_settings_tab") });
			var control = page as SettingsControl;
			if (control != null)
			{
				MpSettingsTab.Attach(__instance, control);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SettingsWindow multiplayer tab failed: {ex.Message}");
		}
	}
}
