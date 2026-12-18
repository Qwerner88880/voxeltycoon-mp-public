using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Cities;

namespace VoxelTycoonMP.Patches;

[HarmonyPatch(typeof(CityRoadSpawner), "SpawnRoad", new Type[]
{
	typeof(City),
	typeof(CityRoadCollection),
	typeof(QuickRandom)
})]
// Города строят дороги только на хосте.
public static class CityRoadSpawner_SpawnRoad_Patch
{
	private static bool Prefix(ref bool __result)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			return true;
		}
		__result = false;
		return false;
	}
}
