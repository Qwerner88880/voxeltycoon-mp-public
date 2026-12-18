using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Tracks.Conveyors;

namespace VoxelTycoonMP.Patches;

[HarmonyPatch(typeof(ConveyorCargoManager), "Spawn", new Type[]
{
	typeof(Item),
	typeof(ConveyorConnection),
	typeof(float)
})]
// Груз появился на конвейере: хост сообщает клиентам.
public static class ConveyorCargoManager_Spawn_Patch
{
	private static void Postfix(ConveyorCargo __result, Item item, ConveyorConnection connection, float connectionPosition)
	{
		if (__result != null)
		{
			ModEntry.Conveyor?.OnHostSpawn(__result, item, connection, connectionPosition, ModEntry.Net);
		}
	}
}
