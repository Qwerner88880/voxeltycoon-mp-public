using HarmonyLib;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Коннектор без привязанного склада или без выхода не участвует в сети складов (иначе игра падает на недостроенном коннекторе).
[HarmonyPatch(typeof(ConveyorConnector), "GetConnectedNodes")]
public static class ConveyorConnector_GetConnectedNodes_Patch
{
	private static bool Prefix(ConveyorConnector __instance)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive)
			{
				return true;
			}
			if (__instance.StorageBuilding == null)
			{
				return false;
			}
			try
			{
				if (__instance.SpawnConnection == null)
				{
					return false;
				}
			}
			catch (System.Exception swallowed)
			{
				MpLog.Swallowed("ConveyorConnector_GetConnectedNodes_Patch.Prefix near SpawnConnectionProp.GetValue", swallowed);
				return false;
			}
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("ConveyorConnector_GetConnectedNodes_Patch.Prefix near StorageBuildingProp.GetValue", swallowed);
			return false;
		}
		return true;
	}
}
