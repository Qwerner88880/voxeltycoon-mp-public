using HarmonyLib;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Машина убрана из депо: хост сообщает клиентам.
[HarmonyPatch(typeof(VehicleDepot), "RemoveVehicle")]
public static class VehicleDepot_RemoveVehicle_Patch
{
	private static void Postfix(Vehicle vehicle, VehicleDepot __instance)
	{
		var net = ModEntry.Net;
		if (net != null && net.IsActive && net.IsHost)
		{
			// Трейс только в сетевой сессии на хосте: он breadcrumbs отправки
			// SendDepotMembership (TX-лога у самого отправителя нет), в соло молчим.
			MpLog.Info($"VEHTRACE game depot remove id={(vehicle != null ? vehicle.Id : (-1))} depot={__instance.Position}");
			VehicleSync.SendDepotMembership(vehicle, __instance, added: false);
		}
	}
}
