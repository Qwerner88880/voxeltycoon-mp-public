using HarmonyLib;
using VoxelTycoon.Game.UI;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Окно настроек закрылось — вкладка мультиплеера отсоединяется.
// SettingsWindow не переопределяет OnClose (ближайшая реализация в цепочке — TabbedRichWindow.OnClose):
// патч вешается на неё, а фильтр по типу отсекает остальные TabbedRichWindow-окна.
[HarmonyPatch(typeof(TabbedRichWindow), "OnClose")]
public static class SettingsWindow_OnClose_Patch
{
	private static void Postfix(TabbedRichWindow __instance)
	{
		if (__instance is SettingsWindow window)
		{
			MpSettingsTab.Detach(window);
		}
	}
}
