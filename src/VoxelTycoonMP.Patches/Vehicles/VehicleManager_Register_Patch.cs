using HarmonyLib;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Patches;

// Машина появилась в мире: хост сообщает клиентам.
[HarmonyPatch(typeof(VehicleManager), "Register")]
public static class VehicleManager_Register_Patch
{
	private static void Postfix(Vehicle vehicle)
	{
		VehicleSync.SendLifecycleAdded(vehicle);
	}
}
