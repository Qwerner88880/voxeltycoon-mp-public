using System;
using HarmonyLib;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Patches;

[HarmonyPatch(typeof(VehicleDestinationLocationManager), "CreateLocation", new Type[]
{
	typeof(VehicleStation),
	typeof(string)
})]
// Пока клиент ставит здание, место назначения для станции не создаётся — его пришлёт хост.
public static class VehicleDestinationLocationManager_CreateLocationStation_Patch
{
	private static bool Prefix(ref VehicleStationLocation __result)
	{
		if (ClientBuildWindowHelper.IsClientBuildWindow())
		{
			__result = null;
			return false;
		}
		return true;
	}
}
