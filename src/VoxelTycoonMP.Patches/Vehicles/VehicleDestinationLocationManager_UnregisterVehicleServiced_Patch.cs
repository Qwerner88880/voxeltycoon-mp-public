using System;
using HarmonyLib;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Снятие учёта «машина обслуживает точку» бросает InvalidOperationException, если машина там
// уже не числится (задача пришла из синхронизации, где учёт не заводился). Исключение шло
// сквозь Schedule.Clean() и откатывало всю правку маршрута целиком («ReplaceSchedule failed»,
// «ApplyRouteCore failed: This vehicle was not added or is already removed»). Само снятие при
// отсутствии записи — безвредный no-op, поэтому исключение гасится.
[HarmonyPatch(typeof(VehicleDestinationLocationManager), "UnregisterVehicleServiced")]
public static class VehicleDestinationLocationManager_UnregisterVehicleServiced_Patch
{
	private static Exception Finalizer(Exception __exception)
	{
		// гасим только в активной МП-сессии: в соло исключение — подлинный баг игры,
		// его нужно видеть, а не глотать (как Car_InvalidateAllowedVelocity_Patch)
		var net = ModEntry.Net;
		if (net != null && net.IsActive && __exception is InvalidOperationException)
		{
			MpLog.Dbg($"UnregisterVehicleServiced: not registered — ignored ({__exception.Message})");
			return null;
		}
		return __exception;
	}
}
