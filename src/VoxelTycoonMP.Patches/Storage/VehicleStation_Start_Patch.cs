using HarmonyLib;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Patches;

// Мод ставит станцию соседа в одном кадре, и Start приходит уже после постройки. Пассажирская станция
// регистрировалась второй раз: ошибка в логе игры и второй счётчик пассажиров поверх первого.
[HarmonyPatch(typeof(VehicleStation), "Start")]
public static class VehicleStation_Start_Patch
{
	private static bool Prefix(VehicleStation __instance)
	{
		return __instance.VirtualWarehouse?.Indicator == null;
	}
}
