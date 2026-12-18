using System;
using HarmonyLib;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Крушение машины происходит только на хосте; клиент получает результат от него.
[HarmonyPatch(typeof(Vehicle), "ExplodeUnits")]
public static class Vehicle_ExplodeUnits_Patch
{
	private static bool Prefix()
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && !net.IsHost)
			{
				MpLog.Info("CRASH-EXPLODE suppressed on client: effect comes from host broadcast");
				return false;
			}
			return true;
		}
		catch (Exception ex)
		{
			// на хосте действие обязано выполниться (локальная истина);
			// на клиенте блок — без интента мутация была бы десинком
			MpLog.Error($"PREFIX-FAIL ExplodeUnits: {ex.Message}");
			var netPref = ModEntry.Net;
			return netPref == null || !netPref.IsActive || netPref.IsHost;
		}
	}
}
