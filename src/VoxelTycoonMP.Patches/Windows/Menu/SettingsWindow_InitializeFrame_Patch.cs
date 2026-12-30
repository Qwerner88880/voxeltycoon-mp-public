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
#if GAME_089
	private static readonly MethodInfo AddPageMethod = AccessTools.Method(typeof(SettingsWindow),
		"AddPage", new Type[] { typeof(string) }, null);
#else
	private static readonly MethodInfo AddPageMethod = AccessTools.Method(typeof(SettingsWindow),
		"AddPage", new Type[] { typeof(string), typeof(Action<SettingsControl>) }, null);
#endif

	private static void Postfix(SettingsWindow __instance)
	{
		try
		{
			if (AddPageMethod == null)
			{
				MpLog.Error("SettingsWindow.AddPage not found — вкладка мультиплеера недоступна");
				return;
			}
#if GAME_089
			if (AddPageMethod.Invoke(__instance, new object[] { MpStrings.Get("mp_settings_tab") }) is SettingsControl page)
			{
				MpSettingsTab.Attach(__instance, page);
			}
#else
			// 0.90.0.1: AddPage(string, Action<SettingsControl>) создаёт SettingsPage
			// и вызывает setup при первом выборе вкладки; старого возврата страницы нет.
			Action<SettingsControl> setup = control =>
			{
				if (control != null)
				{
					MpSettingsTab.Attach(__instance, control);
				}
			};
			AddPageMethod.Invoke(__instance, new object[] { MpStrings.Get("mp_settings_tab"), setup });
#endif
		}
		catch (Exception ex)
		{
			MpLog.Error($"SettingsWindow multiplayer tab failed: {ex.Message}");
		}
	}
}
