using HarmonyLib;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Patches;

// Машина исчезла из мира: хост сообщает клиентам.
[HarmonyPatch(typeof(VehicleManager), "Unregister")]
public static class VehicleManager_Unregister_Patch
{
	private static void Postfix(Vehicle vehicle)
	{
		VehicleSync.SendLifecycleRemoved(vehicle);
	}
}
