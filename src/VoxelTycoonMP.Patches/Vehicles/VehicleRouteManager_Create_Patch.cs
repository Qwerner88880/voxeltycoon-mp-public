using HarmonyLib;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Tasks;

namespace VoxelTycoonMP.Patches;

// Игра предлагает сохранить маршрут только свободной машине, но пока игрок вводит имя, машину на маршрут может
// поставить другой. Create её оттуда не вычёркивает: она остаётся в списках обоих, и удаление прежнего отвязывает
// её от нового — дальше маршрут у этого игрока уже не чинится.
[HarmonyPatch(typeof(VehicleRouteManager), nameof(VehicleRouteManager.Create))]
public static class VehicleRouteManager_Create_Patch
{
	private static void Prefix(Vehicle vehicle)
	{
		vehicle.Route?.Unset(vehicle);
	}
}
