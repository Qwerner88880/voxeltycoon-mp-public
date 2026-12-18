using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using VoxelTycoon.Game.UI;
using VoxelTycoon.UI;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Пункт «Мультиплеер» в игровом меню (Esc).
[HarmonyPatch(typeof(InGameMenuPopup), "AddItems")]
public static class InGameMenuPopup_AddItems_Patch
{
	private static readonly MethodInfo AddItemMethod = AccessTools.Method(typeof(InGameMenuPopup), "AddItem", null, null);

	private static readonly FieldInfo ItemsContainerField = AccessTools.Field(typeof(InGameMenuPopup), "_itemsContainer");

	private static void Postfix(InGameMenuPopup __instance)
	{
		try
		{
			if (AddItemMethod == null)
			{
				MpLog.Error("InGameMenuPopup.AddItem not found — пункт меню мультиплеера недоступен");
				return;
			}
			object containerObj = ItemsContainerField?.GetValue(__instance);
			var container = containerObj as Transform;
			int childCountBefore = container != null ? container.childCount : (-1);
			var popup = __instance;
			AddItemMethod.Invoke(__instance, new object[]
			{
				FontIcon.Fa6Solid("\uf0c0"),
				MpStrings.Get("mp_menu_item"),
				() =>
				{
					try
					{
						popup.Hide();
					}
					catch (Exception ex)
					{
						MpLog.Dbg($"InGameMenuPopup_AddItems_Patch.Postfix: popup.Hide failed: {ex.Message}");
					}
					PlayersWindow.Open();
				}
			});
			if (container != null && container.childCount == childCountBefore + 1)
			{
				var child = container.GetChild(container.childCount - 1);
				child.SetSiblingIndex(child.GetSiblingIndex() - 1);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"InGameMenuPopup multiplayer item failed: {ex.Message}");
		}
	}
}
