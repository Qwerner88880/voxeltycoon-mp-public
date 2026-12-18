using HarmonyLib;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Patches;

// Машина снята с путей: хост сообщает клиентам.
[HarmonyPatch(typeof(TrackUnit), "Detach")]
public static class TrackUnit_Detach_Patch
{
	private static void Postfix(TrackUnit __instance)
	{
		var net = ModEntry.Net;
		if (net != null && net.IsActive && net.IsHost)
		{
			var vehicle = __instance as Vehicle;
			if (vehicle != null)
			{
				VehicleSync.SendAttachState(vehicle, attached: false);
			}
		}
	}
}
