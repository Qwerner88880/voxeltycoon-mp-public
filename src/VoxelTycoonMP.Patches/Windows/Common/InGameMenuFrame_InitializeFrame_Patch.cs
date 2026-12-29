using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon.Game.UI;
using VoxelTycoon.MainMenu.UI;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Пункт «Мультиплеер» в игровом меню (Esc). В 0.90.0.1 InGameMenuPopup заменён
// на InGameMenuFrame; пункты создаются через MainMenuItem.Create(Transform, ...),
// контейнер — приватное поле _menu (внутри него MainMenuFrame.PrepareMenu создаёт Items).
[HarmonyPatch(typeof(InGameMenuFrame), "InitializeFrame")]
public static class InGameMenuFrame_InitializeFrame_Patch
{
	private static readonly FieldInfo MenuField = AccessTools.Field(typeof(InGameMenuFrame), "_menu");

	private static void Postfix(InGameMenuFrame __instance)
	{
		try
		{
			var menu = MenuField?.GetValue(__instance) as Transform;
			var items = menu != null ? menu.Find("Items") : null;
			if (items == null)
			{
				MpLog.Error("InGameMenuFrame: контейнер _menu/Items не найден — пункт меню мультиплеера недоступен");
				return;
			}
			var frame = __instance;
			var item = MainMenuItem.Create(items, MpStrings.Get("mp_menu_item"), () =>
			{
				try
				{
					frame.Hide();
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"InGameMenuFrame_InitializeFrame_Patch: frame.Hide failed: {ex.Message}");
				}
				PlayersWindow.Open();
			});
			if (item != null)
			{
				var layout = item.GetComponent<VerticalLayoutGroup>();
				if (layout != null)
				{
					layout.childAlignment = TextAnchor.MiddleRight;
				}
				item.transform.SetSiblingIndex(item.transform.GetSiblingIndex() - 1);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"InGameMenuFrame multiplayer item failed: {ex.Message}");
		}
	}
}
