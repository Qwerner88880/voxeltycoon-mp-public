using HarmonyLib;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Машина выпущена из депо: хост сообщает клиентам.
[HarmonyPatch(typeof(VehicleDepot), "ReleaseVehicleInternal")]
public static class VehicleDepot_ReleaseVehicleInternal_Patch
{
	private static void Postfix(Vehicle vehicle, VehicleDepot __instance)
	{
		var net = ModEntry.Net;
		if (net != null && net.IsActive && net.IsHost)
		{
			// Трассировка — только в сетевой сессии (VEHTRACE-семейство): в соло
			// выпуски из депо не диагностируются, строка и интерполяция не нужны.
			var spawnConnection = __instance.SpawnConnection;
			string spawnText = spawnConnection != null && spawnConnection.Track != null
				? $"{spawnConnection.Track.AssetId} c{spawnConnection.Index}"
				: "DEAD";
			MpLog.Info($"VEHTRACE game release id={(vehicle != null ? vehicle.Id : -1)} depot={__instance.Position} spawn={spawnText}");
			VehicleSync.SendDepotMembership(vehicle, __instance, added: false);
		}
	}
}
