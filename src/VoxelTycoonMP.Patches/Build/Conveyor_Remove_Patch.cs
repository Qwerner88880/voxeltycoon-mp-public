using HarmonyLib;
using VoxelTycoon.Tracks.Conveyors;

namespace VoxelTycoonMP.Patches;

// Лента вычёркивает себя из списка конвейеров ещё до общего Building.Remove. Когда мод останавливал только
// общий снос, она оставалась стоять без учёта, и снести её потом было нельзя ни гостю, ни по команде хоста
[HarmonyPatch(typeof(Conveyor), nameof(Conveyor.Remove))]
public static class Conveyor_Remove_Patch
{
	private static bool Prefix(Conveyor __instance)
	{
		return !RemovalFlow.ShouldBlockLocalRemoval(__instance);
	}
}
