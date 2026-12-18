using HarmonyLib;
using UnityEngine;
using VoxelTycoon.Game.UI.ModernUI;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Панель скорости: у клиента кнопки и горячие клавиши (пауза, 1/2/3, быстрее/медленнее) не должны
// даже пытаться менять скорость. Все пути ведут в TimeControls.SetTimeScale: блокируем её у клиента
// (иначе панель запоминала новую скорость, хотя TimeManager её не принял) и показываем, что
// скоростью управляет хост. Применение хостовой скорости идёт через TimeSyncState.ApplyingFromNetwork.
[HarmonyPatch(typeof(TimeControls), "SetTimeScale")]
public static class TimeControls_SetTimeScale_Patch
{
	private static float _lastNoticeAt = -10f;

	private static bool Prefix()
	{
		var net = ModEntry.Net;
		bool clientLocalChange = net != null && net.IsActive && !net.IsHost && !TimeSyncState.ApplyingFromNetwork;
		if (!clientLocalChange)
		{
			return true;
		}
		if (Time.unscaledTime - _lastNoticeAt > 3f)
		{
			_lastNoticeAt = Time.unscaledTime;
			ModEntry.ShowNotification(MpStrings.Get("mp_speed_host_only"));
		}
		return false;
	}
}
