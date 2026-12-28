using HarmonyLib;
using VoxelTycoon.Buildings;
using VoxelTycoon.Researches;

namespace VoxelTycoonMP.Patches;

// Лаборатории работают только на хосте.
[HarmonyPatch(typeof(Lab), "Update")]
public static class Lab_Update_Patch
{
	private static bool Prefix(Lab __instance)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			return true;
		}
		RefreshConnectors(__instance);
		return false;
	}

	// Вид входов и выходов конвейера у лабораторий и шахт игра меняет в общем Update здания,
	// а он на клиенте пропускается вместе с работой: новый вход выглядел как выход.
	internal static void RefreshConnectors(StorageNetworkBuilding building)
	{
		var connectors = building.GetConnectors();
		for (int i = 0; i < connectors.Count; i++)
		{
			connectors[i].OnUpdate();
		}
	}
}
