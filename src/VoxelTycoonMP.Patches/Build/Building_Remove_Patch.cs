using HarmonyLib;
using VoxelTycoon.Buildings;

namespace VoxelTycoonMP.Patches;

// Снос здания на клиенте идёт через подтверждение хоста: локальный снос блокируется, пока ответа нет.
// Исключения и политику отказа (fail-open: сбой = не блокировать) владеет RemovalFlow.ShouldBlockLocalRemoval.
[HarmonyPatch(typeof(Building), "Remove")]
public static class Building_Remove_Patch
{
	private static bool Prefix(Building __instance)
	{
		return !RemovalFlow.ShouldBlockLocalRemoval(__instance);
	}
}
