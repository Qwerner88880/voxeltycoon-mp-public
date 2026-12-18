using System;
using HarmonyLib;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Переименование станции и депо: сеттер имени локации достигается только из диалога
// переименования (загрузка мира пишет поле напрямую). Хост применяет имя сам (игра) и
// рассылает; гость вместо присваивания отправляет хосту намерение
[HarmonyPatch(typeof(VehicleDestinationLocation), "set_Name")]
public static class VehicleDestinationLocation_SetName_Patch
{
	private static bool Prefix(VehicleDestinationLocation __instance, string value)
	{
		try
		{
			if (!RenameSync.IsRenameFromUi(typeof(VehicleDestinationLocation_SetName_Patch)) || ModEntry.Net.IsHost)
			{
				return true;
			}
			return RenameSync.SendIntent(__instance.Building, value);
		}
		catch (Exception ex)
		{
			MpLog.Error($"VehicleDestinationLocation_SetName_Patch prefix failed: {ex.Message}");
			return true;
		}
	}

	private static void Postfix(VehicleDestinationLocation __instance)
	{
		try
		{
			if (RenameSync.IsRenameFromUi(typeof(VehicleDestinationLocation_SetName_Patch)) && ModEntry.Net.IsHost)
			{
				RenameSync.PublishLocalRename(__instance.Building);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"VehicleDestinationLocation_SetName_Patch postfix failed: {ex.Message}");
		}
	}
}
