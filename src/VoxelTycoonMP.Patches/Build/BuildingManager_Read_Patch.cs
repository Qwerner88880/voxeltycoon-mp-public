using HarmonyLib;
using VoxelTycoon.Buildings;

namespace VoxelTycoonMP.Patches;

// Пока игра читает здания из сейва, синхронизация роста городов не реагирует на «появившиеся» здания.
[HarmonyPatch(typeof(BuildingManager), "Read")]
public static class BuildingManager_Read_Patch
{
	private static void Prefix()
	{
		CityGrowthSync.SuppressRestore = true;
	}

	// Finalizer, не Postfix: исключение в оригинальном Read пропускает Postfix —
	// SuppressRestore оставался true до конца сессии и глушил всю restore-логику
	// (тот же урок, что Lab_InvalidateState_Patch)
	private static void Finalizer()
	{
		CityGrowthSync.SuppressRestore = false;
	}
}
