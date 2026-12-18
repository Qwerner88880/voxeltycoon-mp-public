using System;
using HarmonyLib;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Patches;

[HarmonyPatch(typeof(VehicleDestinationLocationManager), "CreateLocation", new Type[]
{
	typeof(VehicleDepot),
	typeof(string)
})]
// Пока клиент ставит здание, место назначения для депо не создаётся — его пришлёт хост.
public static class VehicleDestinationLocationManager_CreateLocationDepot_Patch
{
	private static bool Prefix(ref VehicleDepotLocation __result)
	{
		if (ClientBuildWindowHelper.IsClientBuildWindow())
		{
			__result = null;
			return false;
		}
		return true;
	}
}
