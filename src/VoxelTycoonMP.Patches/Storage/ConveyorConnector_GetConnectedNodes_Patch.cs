using System.Reflection;
using HarmonyLib;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Коннектор без привязанного склада или без выхода не участвует в сети складов (иначе игра падает на недостроенном коннекторе).
[HarmonyPatch(typeof(ConveyorConnector), "GetConnectedNodes")]
public static class ConveyorConnector_GetConnectedNodes_Patch
{
	private static readonly PropertyInfo SpawnConnectionProp = typeof(ConveyorConnector).GetProperty("SpawnConnection");

	private static readonly PropertyInfo StorageBuildingProp = typeof(ConveyorConnector).GetProperty("StorageBuilding");

	private static bool Prefix(object __instance)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive)
			{
				return true;
			}
			if (StorageBuildingProp?.GetValue(__instance, null) == null)
			{
				return false;
			}
			try
			{
				if (SpawnConnectionProp?.GetValue(__instance, null) == null)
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
