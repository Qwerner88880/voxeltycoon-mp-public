using HarmonyLib;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Patches;

// Пока игра читает транспорт из сейва, синхронизация транспорта не реагирует на «появившиеся» машины.
[HarmonyPatch(typeof(TrackUnitManager), "Read")]
public static class TrackUnitManager_Read_Patch
{
	private static void Prefix()
	{
		VehicleSync.SuppressRestore = true;
	}

	// Finalizer вместо Postfix: исключение в Read пропускало Postfix и оставляло
	// SuppressRestore=true до конца сессии
	private static void Finalizer()
	{
		VehicleSync.SuppressRestore = false;
	}
}
