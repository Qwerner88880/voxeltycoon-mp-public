using System;
using HarmonyLib;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Patches;

// Обслуживание транспорта выполняет только хост. Списание за обслуживание
// на хосте идёт с компании — владельца машины, а не Company.Current хоста.
[HarmonyPatch(typeof(VehicleMaintenanceManager), "TryDoMaintenance")]
public static class VehicleMaintenanceManager_TryDoMaintenance_Patch
{
	private static bool Prefix(Vehicle vehicle, out IDisposable __state)
	{
		var net = ModEntry.Net;
		if (net != null && net.IsActive && !net.IsHost)
		{
			__state = null;
			return false;
		}
		__state = ScopedCompany.Push(vehicle.OrNull()?.Company);
		return true;
	}

	private static void Finalizer(IDisposable __state)
	{
		__state?.Dispose();
	}
}
