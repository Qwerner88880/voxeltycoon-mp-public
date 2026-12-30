using HarmonyLib;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Patches;

// Пока клиент ставит здание, старое место назначения не восстанавливается.
//
// Станцию снесли, а в маршруте она осталась: игра ждёт, что на её месте построят новую. Маршрут, отправленный
// в это время, уходит гостю без неё. Когда новая построена, хост отправляет маршрут ещё раз, целиком.
[HarmonyPatch(typeof(VehicleDestinationLocationManager), "Resurrect")]
public static class VehicleDestinationLocationManager_Resurrect_Patch
{
	private static bool Prefix()
	{
		return !ClientBuildWindowHelper.IsClientBuildWindow();
	}

	private static void Postfix(VehicleDestinationLocationManager __instance, VehicleDestinationLocation location, Building building)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsHost || building == null || location?.Building != building)
		{
			return;
		}
		var vehicles = __instance.GetServicedVehicles(location);
		for (int i = 0; i < vehicles.Count; i++)
		{
			ScheduleEditDetector.Mark(vehicles[i].Schedule);
		}
	}
}
