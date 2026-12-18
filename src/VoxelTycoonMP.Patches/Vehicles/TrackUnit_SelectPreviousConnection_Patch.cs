using HarmonyLib;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP.Patches;

// Постановка машины на пути ищет предыдущую связь перебором продолжений: на конце с несколькими
// продолжениями игра тянет случайное (TrackUnit.SelectPreviousConnection, а SelectFirstConnection
// никто не выставляет). В одиночке так бывает один раз — при постановке на путь. У гостя мод
// ставит машину каждый кадр, и тело поезда на стрелке перескакивало с ветки на ветку каждый кадр.
// Известный предшественник — связь, с которой машина приехала на эту, — вместо жребия.
// Известного нет — игра выбирает сама, и её выбор запоминается: ветка случайная, но одна
[HarmonyPatch(typeof(TrackUnit), "SelectPreviousConnection")]
public static class TrackUnit_SelectPreviousConnection_Patch
{
	private static bool Prefix(TrackUnit __instance, TrackConnection connection, ref TrackConnection __result)
	{
		TrackConnection known = ModEntry.VehiclePositions?.KnownPredecessorOf(__instance, connection);
		if (known == null)
		{
			return true;
		}
		__result = known;
		return false;
	}

	private static void Postfix(TrackUnit __instance, TrackConnection connection, TrackConnection __result)
	{
		var net = ModEntry.Net;
		if (net != null && net.IsActive && !net.IsHost)
		{
			ModEntry.VehiclePositions?.RememberChosenPredecessor(__instance, connection, __result);
		}
	}
}
