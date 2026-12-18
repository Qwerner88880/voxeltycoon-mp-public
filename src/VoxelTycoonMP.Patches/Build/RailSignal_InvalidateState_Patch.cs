using HarmonyLib;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Состояние сигналов (красный или зелёный) считает только хост.
[HarmonyPatch(typeof(RailSignal), "InvalidateState")]
public static class RailSignal_InvalidateState_Patch
{
	private static bool Prefix()
	{
		try
		{
			var net = ModEntry.Net;
			return net == null || !net.IsActive || net.IsHost;
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("RailSignal_InvalidateState_Patch.Prefix", swallowed);
			return true;
		}
	}
}
