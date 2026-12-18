using HarmonyLib;
using VoxelTycoon;
using VoxelTycoonMP.Net;
using VoxelTycoon.Serialization;

namespace VoxelTycoonMP.Patches;

// Скоростью игры управляет хост: клиент изменить её не может, а разошедшееся значение возвращается к хостовому.
[HarmonyPatch(typeof(TimeManager), "set_TimeScale")]
public static class TimeManager_SetTimeScale_Patch
{
	private static bool Prefix(TimeManager __instance, float value)
	{
		// при загрузке мира сеттер восстанавливает значение из сейва — блокировать нельзя
		if (SaveManager.LoadingMetadata != null)
		{
			return true;
		}
		var net = ModEntry.Net;
		if (net != null && net.IsActive && !net.IsHost && !TimeSyncState.ApplyingFromNetwork)
		{
			return false;
		}
		return true;
	}

	private static void Postfix(TimeManager __instance)
	{
		if (ModEntry.Net == null
			|| !ModEntry.Net.IsActive
			|| ModEntry.Net.IsHost
			|| TimeSyncState.ApplyingFromNetwork
			|| !TimeSyncState.HostTimeScale.HasValue)
		{
			return;
		}
		// при загрузке мира и после потери линка доводка не выполняется
		if (SaveManager.LoadingMetadata != null || MultiplayerState.ClientFrozen)
		{
			return;
		}
		if (__instance.TimeScale == TimeSyncState.HostTimeScale.Value)
		{
			return;
		}
		// доводка обязана идти в режиме авторитетного применения: обычная запись
		// блокируется собственным префиксом, значение не меняется и postfix
		// запускается снова — бесконечная рекурсия
		TimeSyncState.ApplyingFromNetwork = true;
		try
		{
			__instance.TimeScale = TimeSyncState.HostTimeScale.Value;
		}
		finally
		{
			TimeSyncState.ApplyingFromNetwork = false;
		}
	}
}
