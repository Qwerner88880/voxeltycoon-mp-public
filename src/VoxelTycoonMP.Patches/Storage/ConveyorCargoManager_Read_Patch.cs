using System;
using HarmonyLib;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// После чтения грузов из сейва: хост делает полную рассылку, клиент сверяет загруженное.
[HarmonyPatch(typeof(ConveyorCargoManager), "Read")]
public static class ConveyorCargoManager_Read_Patch
{
	private static void Prefix()
	{
		ConveyorSync.SuppressRestore = true;
	}

	// Finalizer вместо Postfix: исключение в Read пропускало Postfix — флаг
	// оставался взведённым до конца сессии, а FullResync/OnClientRestoreDone
	// не выполнялись
	private static void Finalizer()
	{
		ConveyorSync.SuppressRestore = false;
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive)
			{
				if (net.IsHost)
				{
					ModEntry.Conveyor?.FullResync(net);
				}
				else
				{
					ModEntry.Conveyor?.OnClientRestoreDone();
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ConveyorCargoManager_Read_Patch.Finalizer failed: {ex.Message}");
		}
	}
}
