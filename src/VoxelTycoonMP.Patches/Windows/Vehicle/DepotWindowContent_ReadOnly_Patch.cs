using System;
using HarmonyLib;
using UnityEngine;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// В окне чужого депо скрыты кнопки копирования, продажи и выпуска машин.
[HarmonyPatch(typeof(DepotWindowContent), "Initialize")]
public static class DepotWindowContent_ReadOnly_Patch
{
	private static void Postfix(DepotWindowContent __instance, DepotWindow window)
	{
		try
		{
			var depot = window != null ? ((IVehicleDepotPickerToolTarget)window).Depot : null;
			if (ForeignReadOnly.IsForeign(depot.OrNull()?.Company))
			{
				// CopyButton — public-поле DepotWindowContent, рефлексия не нужна.
				var copyButton = __instance.CopyButton;
				if (copyButton != null)
				{
					copyButton.gameObject.SetActive(false);
				}
				HideByPath(__instance.transform, "Header/SellAll");
				HideByPath(__instance.transform, "Header/ReleaseAll");
				HideByPath(__instance.transform, "Footer");
				MpLog.Dbg("READONLY: depot window of foreign company — controls hidden");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"DepotWindow read-only failed: {ex.Message}");
		}
	}

	private static void HideByPath(Transform root, string path)
	{
		var child = root.Find(path);
		if (child != null)
		{
			child.gameObject.SetActive(false);
		}
	}
}
