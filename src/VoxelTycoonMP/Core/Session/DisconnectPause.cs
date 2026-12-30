using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Ожидание отключившихся игроков: пауза, диалог «продолжить без игрока», кого ещё ждём.
// Живёт вместе с ModEntry: конец сессии эпизод сам не снимает, это делает EndHosting.
internal sealed class DisconnectPause
{
	private bool _pausedForDisconnect;

	private bool _wasPausedBeforeDisconnect;

	private bool _applyingDisconnectPause;

	private float _disconnectDeadlineAt;

	private bool _disconnectDialogShown;

	private string _disconnectEpisodeName = "";

	// кого ждём после обрыва связи. Раньше ждали одного: при 3+ игроках вернувшийся (или вошедший новый) игрок
	// снимал паузу и писал «вернулся» за другого, хотя второй отвалившийся ещё не вернулся
	// ключ — личность игрока (SteamId/guid), значение — имя для сообщений: по одному имени два игрока
	// с одинаковым ником сливались в одну запись
	private readonly Dictionary<string, string> _disconnectWaiting = new(StringComparer.Ordinal);

	private static void NotifyStatic(string message)
	{
		ModEntry.NotifyStatic(message);
	}

	internal bool IsActive => _pausedForDisconnect;

	internal bool IsWaitingFor(string key)
	{
		return _disconnectWaiting.ContainsKey(key);
	}

	// Ожидаемый игрок вошёл в мир: когда ждать больше некого, пауза снимается
	internal void PlayerReady(int peerKey)
	{
		if (_pausedForDisconnect)
		{
			string returnedKey = IdentityKeyOf(peerKey);
			if (_disconnectWaiting.TryGetValue(returnedKey, out var returnedName))
			{
				_disconnectWaiting.Remove(returnedKey);
				NotifyStatic(MpStrings.Get("mp_dc_returned", returnedName));
			}
			if (_disconnectWaiting.Count == 0)
			{
				ReleaseDisconnectPause();
			}
			else
			{
				_disconnectEpisodeName = string.Join(", ", _disconnectWaiting.Values);
			}
		}
	}

	// Ушедший всё-таки вышел намеренно: его больше не ждём
	internal void StopWaitingFor(string recoveryKey)
	{
		bool removed = _disconnectWaiting.Remove(recoveryKey);
		if (removed && _disconnectWaiting.Count > 0)
		{
			_disconnectEpisodeName = string.Join(", ", _disconnectWaiting.Values);
		}
		else if (removed && _pausedForDisconnect)
		{
			ReleaseDisconnectPause();
		}
	}

	/// <summary>Личность игрока для ожидания после обрыва: SteamId, иначе guid, иначе имя.</summary>
	internal static string IdentityKeyOf(int peerKey)
	{
		ulong steamId = SteamIdentityRegistry.SteamIdOf(peerKey);
		if (steamId != 0)
		{
			return "s:" + steamId;
		}
		string guid = PlayerRegistry.IdentityGuidOfPeer(peerKey);
		if (!string.IsNullOrEmpty(guid))
		{
			return "g:" + guid;
		}
		return "n:" + (HostPeerRegistry.Find(peerKey)?.PlayerName ?? "");
	}

	internal void StartDisconnectEpisode(string playerName, string key)
	{
		playerName ??= "";
		if (_pausedForDisconnect)
		{
			_disconnectWaiting[key] = playerName;
			_disconnectEpisodeName = string.Join(", ", _disconnectWaiting.Values);
			NotifyStatic(MpStrings.Get("mp_dc_paused", playerName));
			MpCornerNotifications.ShowDisconnect(_disconnectEpisodeName,
				() => _disconnectDeadlineAt - Time.realtimeSinceStartup, ContinueWithoutPlayer);
			MpLog.Info($"DISCONNECT-EPISODE: already waiting — also waiting for {playerName}, timer not restarted");
			return;
		}
		_disconnectWaiting.Clear();
		_disconnectWaiting[key] = playerName;
		_pausedForDisconnect = true;
		_disconnectDialogShown = false;
		_disconnectEpisodeName = playerName;
		_disconnectDeadlineAt = Time.realtimeSinceStartup + 120f;
		try
		{
			var timeManager = LazyManager<TimeManager>.Current;
			_wasPausedBeforeDisconnect = timeManager.ForcedPause;
			if (!timeManager.ForcedPause)
			{
				_applyingDisconnectPause = true;
				try
				{
					timeManager.ForcedPause = true;
				}
				finally
				{
					_applyingDisconnectPause = false;
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"Disconnect pause failed: {ex.Message}");
		}
		NotifyStatic(MpStrings.Get("mp_dc_paused", playerName));
		MpCornerNotifications.ShowDisconnect(_disconnectEpisodeName,
			() => _disconnectDeadlineAt - Time.realtimeSinceStartup, ContinueWithoutPlayer);
		MpLog.Info($"DISCONNECT-EPISODE: waiting up to 120s for {playerName}");
	}

	internal void CheckDisconnectEpisode()
	{
		if (_pausedForDisconnect && !_disconnectDialogShown && Time.realtimeSinceStartup >= _disconnectDeadlineAt)
		{
			_disconnectDialogShown = true;
			ContinueWithoutPlayer();
		}
	}

	internal void PromptContinueWithoutPlayer(string playerName, bool immediate)
	{
		try
		{
			if (immediate)
			{
				MpCornerNotifications.ShowDisconnectedNotice(playerName);
			}
			else
			{
				MpCornerNotifications.ShowDisconnect(playerName,
					() => _disconnectDeadlineAt - Time.realtimeSinceStartup, ContinueWithoutPlayer);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"PromptContinueWithoutPlayer failed: {ex.Message}");
		}
	}

	internal void ContinueWithoutPlayer()
	{
		if (_pausedForDisconnect)
		{
			ReleaseDisconnectPause();
			NotifyStatic(MpStrings.Get("mp_dc_continued", _disconnectEpisodeName));
		}
	}

	internal void ReleaseDisconnectPause()
	{
		_disconnectWaiting.Clear();
		_pausedForDisconnect = false;
		_disconnectDialogShown = false;
		MpCornerNotifications.HideDisconnect();
		try
		{
			var timeManager = LazyManager<TimeManager>.IsInitialized ? LazyManager<TimeManager>.Current : null;
			if (timeManager != null && !_wasPausedBeforeDisconnect && timeManager.ForcedPause)
			{
				_applyingDisconnectPause = true;
				try
				{
					timeManager.ForcedPause = false;
					return;
				}
				finally
				{
					_applyingDisconnectPause = false;
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ReleaseDisconnectPause failed: {ex.Message}");
		}
	}
}
