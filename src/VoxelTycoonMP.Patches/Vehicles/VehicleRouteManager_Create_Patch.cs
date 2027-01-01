using System;
using System.Linq;
using HarmonyLib;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Игра предлагает сохранить маршрут только свободной машине, но пока игрок вводит имя, машину на маршрут может
// поставить другой. Create её оттуда не вычёркивает: она остаётся в списках обоих, и удаление прежнего отвязывает
// её от нового — дальше маршрут у этого игрока уже не чинится.
[HarmonyPatch(typeof(VehicleRouteManager), nameof(VehicleRouteManager.Create))]
public static class VehicleRouteManager_Create_Patch
{
	private static void Prefix(Vehicle vehicle, out VehicleRoute __state)
	{
		__state = vehicle != null ? vehicle.Route : null;
		__state?.Unset(vehicle);
	}

	// новый маршрут не создан — машина возвращается на прежний, иначе сбой оставил бы её вовсе без маршрута
	private static Exception Finalizer(Exception __exception, VehicleRouteManager __instance, Vehicle vehicle, VehicleRoute __state)
	{
		if (__exception == null || __state == null || __instance.Routes.ToList().Contains(vehicle.Route))
		{
			return __exception;
		}
		try
		{
			vehicle.Route?.Unset(vehicle);
			VehicleRoute.Set(vehicle, __state);
		}
		catch (Exception ex)
		{
			MpLog.Error($"Vehicle {vehicle.Id} could not be returned to route {__state.Id}: {ex.Message}");
		}
		return __exception;
	}
}
