using System;
using HarmonyLib;
using VoxelTycoon.Researches;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Переименование лаборатории: тот же порядок, что у станции и депо. Сеттер вызывается и при
// загрузке мира (Lab читает имя через свойство) — вызов не игрока перехват пропускает
[HarmonyPatch(typeof(Lab), "set_Name")]
public static class Lab_SetName_Patch
{
	private static bool Prefix(Lab __instance, string value)
	{
		try
		{
			if (!RenameSync.IsRenameFromUi(typeof(Lab_SetName_Patch)) || ModEntry.Net.IsHost)
			{
				return true;
			}
			return RenameSync.SendIntent(__instance, value);
		}
		catch (Exception ex)
		{
			MpLog.Error($"Lab_SetName_Patch prefix failed: {ex.Message}");
			return true;
		}
	}

	private static void Postfix(Lab __instance)
	{
		try
		{
			if (RenameSync.IsRenameFromUi(typeof(Lab_SetName_Patch)) && ModEntry.Net.IsHost)
			{
				RenameSync.PublishLocalRename(__instance);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"Lab_SetName_Patch postfix failed: {ex.Message}");
		}
	}
}
