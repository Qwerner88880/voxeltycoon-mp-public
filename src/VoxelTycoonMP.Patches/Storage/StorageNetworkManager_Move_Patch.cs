using System;
using HarmonyLib;
using VoxelTycoon;

namespace VoxelTycoonMP.Patches;

// Перемещение грузов между складами выполняет только хост.
[HarmonyPatch(typeof(StorageNetworkManager), "Move", new Type[] { })]
public static class StorageNetworkManager_Move_Patch
{
	private static bool Prefix()
	{
		var net = ModEntry.Net;
		if (net != null && net.IsActive)
		{
			return net.IsHost;
		}
		return true;
	}
}
