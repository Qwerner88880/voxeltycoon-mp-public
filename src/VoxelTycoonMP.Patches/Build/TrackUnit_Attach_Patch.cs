using HarmonyLib;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Patches;

// Машина встала на пути: хост сообщает клиентам.
[HarmonyPatch(typeof(TrackUnit), "Attach")]
public static class TrackUnit_Attach_Patch
{
	private static void Postfix(TrackUnit __instance)
	{
		var net = ModEntry.Net;
		if (net != null && net.IsActive && net.IsHost)
		{
			var vehicle = __instance as Vehicle;
			if (vehicle != null)
			{
				VehicleSync.SendAttachState(vehicle, attached: true);
			}
		}
	}
}
