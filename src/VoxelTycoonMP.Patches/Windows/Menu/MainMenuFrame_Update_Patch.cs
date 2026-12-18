using System;
using System.Net.Sockets;
using System.Threading;
using UnityEngine;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Главное меню: пункт «переподключиться» показывает, доступен ли хост, и обратный отсчёт.
// НЕ Harmony-патч (находка 032-F1): игровой Harmony «voxeltycoonmp.poc» ставится только при
// загрузке мира и снимается при выходе в меню, а MainMenuFrame существует лишь в сцене меню —
// постфикс Update никогда не выполнялся (и читал бы _reconnectItem чужой копии сборки).
// Обновление зовётся каждый кадр из MainMenuEntry.OnUpdate — копией сборки меню, которой
// принадлежит и сам пункт; тот же паттерн, что у RefreshLiveDialog.
internal static class MainMenuFrame_Update_Patch
{
	private static int _lastSecond = -1;

	private static float _nextProbeAt;

	private static volatile bool _hostReachable;

	private static volatile bool _probeInFlight;

	internal static void UpdateReconnectItem()
	{
		try
		{
			var reconnectMenuItem = MainMenuFrame_AddMenuItems_Patch.ReconnectMenuItem;
			if (reconnectMenuItem == null || reconnectMenuItem.gameObject == null)
			{
				return;
			}
			string reconnectMenuHost = MultiplayerState.ReconnectMenuHost;
			// без активного реконнекта пункт прячем: его клик в этом состоянии — no-op
			// (обработчик читает ReconnectMenuHost в момент клика); resume-пункт —
			// отдельный пункт меню и живёт независимо (AddMenuItems-патч)
			if (string.IsNullOrEmpty(reconnectMenuHost))
			{
				reconnectMenuItem.gameObject.SetActive(false);
				return;
			}
			float now = Time.realtimeSinceStartup;
			if (now >= MultiplayerState.ReconnectMenuUntil)
			{
				reconnectMenuItem.gameObject.SetActive(false);
				return;
			}
			ProbeHost(reconnectMenuHost, now);
			if (!_hostReachable)
			{
				reconnectMenuItem.gameObject.SetActive(false);
				return;
			}
			reconnectMenuItem.gameObject.SetActive(true);
			int secondsLeft = Math.Max(0, (int)(MultiplayerState.ReconnectMenuUntil - now));
			if (secondsLeft != _lastSecond)
			{
				_lastSecond = secondsLeft;
				reconnectMenuItem.SecondaryText = MpStrings.Get("mp_reconnect_sub", reconnectMenuHost, secondsLeft);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MainMenuFrame_Update_Patch.UpdateReconnectItem failed: {ex.Message}");
		}
	}

	private static void ProbeHost(string host, float now)
	{
		if (now < _nextProbeAt || _probeInFlight)
		{
			return;
		}
		_nextProbeAt = now + 2f;
		// Steam-адреса («sns:<steamId>») TCP-пробой не резолвятся (DNS падает всегда) —
		// пункт реконнекта держался скрытым всё окно; для них считаем хоста достижимым:
		// живость Steam-сессии покажет сама попытка подключения
		if (!string.IsNullOrEmpty(host) && host.StartsWith("sns:", StringComparison.Ordinal))
		{
			_hostReachable = true;
			return;
		}
		_probeInFlight = true;
		int port = NetSession.LastHostPort > 0 ? NetSession.LastHostPort : NetSession.DefaultPort;
		ThreadPool.QueueUserWorkItem(_ =>
		{
			bool hostReachable = false;
			try
			{
				using var probe = new TcpClient();
				var asyncResult = probe.BeginConnect(host, port, null, null);
				if (asyncResult.AsyncWaitHandle.WaitOne(700))
				{
					probe.EndConnect(asyncResult);
					hostReachable = true;
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"MainMenuFrame_Update_Patch.ProbeHost failed: {ex.Message}");
			}
			_hostReachable = hostReachable;
			_probeInFlight = false;
		});
	}
}
