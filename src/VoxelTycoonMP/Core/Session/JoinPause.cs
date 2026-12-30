using System;
using VoxelTycoon;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Пауза хоста, пока гость грузит мир. Живёт вместе с ModEntry: конец сессии её сам не снимает.
internal sealed class JoinPause
{
	private bool _pausedForJoin;

	private bool _hostOverrodePause;

	private bool _applyingJoinPause;

	private bool _wasPausedBeforeJoinLock;

	private static NetSession Net => ModEntry.Net;

	private static void NotifyStatic(string message)
	{
		ModEntry.NotifyStatic(message);
	}

	internal bool IsActive => _pausedForJoin;

	// Хост сам переключил паузу во время входа — после входа её не трогаем
	internal void NoteHostPauseChange()
	{
		if (_pausedForJoin && !_applyingJoinPause)
		{
			_hostOverrodePause = true;
		}
	}

	internal void JoinLockCore()
	{
		if (Net == null || !Net.IsActive || !Net.IsHost || _pausedForJoin)
		{
			return;
		}
		try
		{
			var timeManager = LazyManager<TimeManager>.Current;
			_wasPausedBeforeJoinLock = timeManager.ForcedPause;
			_hostOverrodePause = false;
			_pausedForJoin = true;
			if (!timeManager.ForcedPause)
			{
				_applyingJoinPause = true;
				try
				{
					timeManager.ForcedPause = true;
				}
				finally
				{
					_applyingJoinPause = false;
				}
			}
			NotifyStatic(MpStrings.Get("mp_player_joining_paused"));
		}
		catch (Exception ex)
		{
			MpLog.Error($"JoinLockCore failed: {ex.Message}");
		}
	}

	internal static bool CloseJoinAttempt(int peerKey, bool success, bool keepForRecovery = false)
	{
		if (success)
		{
			return !HostPeerRegistry.AnyLoading();
		}
		if (keepForRecovery)
		{
			return HostPeerRegistry.NonReadyCount() == 0;
		}
		return HostPeerRegistry.Remove(peerKey) == 0;
	}

	internal void ReleaseJoinPause()
	{
		if (_pausedForJoin && Net != null && Net.IsHost)
		{
			// паузу снимаем, но окно джойна гасим только при
			// пустых бэклогах (иначе обгон хвоста реплея) — доснимет ContinueReplayFlush
			if (!HostPeerRegistry.AnyLoading() && !HostPeerRegistry.AnyReplayRemaining())
			{
				MultiplayerState.JoinReplay = false;
			}
			ResumeIfPausedForJoin();
			MpLog.Info("Join attempt finished — join pause released");
		}
	}

	internal void ResumeIfPausedForJoin()
	{
		if (!_pausedForJoin)
		{
			return;
		}
		try
		{
			var timeManager = LazyManager<TimeManager>.Current;
			if (!_wasPausedBeforeJoinLock && !_hostOverrodePause && timeManager.ForcedPause)
			{
				_applyingJoinPause = true;
				try
				{
					timeManager.ForcedPause = false;
				}
				finally
				{
					_applyingJoinPause = false;
				}
			}
			_pausedForJoin = false;
			NotifyStatic(MpStrings.Get("mp_player_loaded_resumed"));
		}
		catch (Exception ex)
		{
			MpLog.Error($"ResumeIfPausedForJoin failed: {ex.Message}");
		}
	}
}
