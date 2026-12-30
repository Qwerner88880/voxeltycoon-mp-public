using System;
using VoxelTycoon;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Пауза мира гостя, пока хост не отвечает, и её снятие.
internal static class LostHostPause
{
	internal static void PauseWorldForLostHost()
	{
		try
		{
			TimeSyncState.ApplyingFromNetwork = true;
			try
			{
				if (LazyManager<TimeManager>.IsInitialized)
				{
					LazyManager<TimeManager>.Current.ForcedPause = true;
				}
			}
			finally
			{
				TimeSyncState.ApplyingFromNetwork = false;
			}
			MpLog.Info("LINK-LOST: мир поставлен на паузу до ответа хоста");
		}
		catch (Exception ex)
		{
			MpLog.Error($"PauseWorldForLostHost: {ex.Message}");
		}
	}

	internal static void UnfreezeAfterHostReturn(ReconnectDriver reconnect)
	{
		try
		{
			if (!MultiplayerState.ClientFrozen)
			{
				return;
			}
			MultiplayerState.ClientFrozen = false;
			ReconnectOverlay.CloseOverlay();
			try
			{
				// OnHostReturned, а не просто Stop: хост ожил без реджойна — вернуть
				// клиенту Ready, иначе он остаётся в Reconnecting до конца сессии
				reconnect?.OnHostReturned();
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"ModEntry.UnfreezeAfterHostReturn: _reconnect.OnHostReturned failed: {ex.Message}");
			}
			TimeSyncState.ApplyingFromNetwork = true;
			try
			{
				if (LazyManager<TimeManager>.IsInitialized && !TimeSyncState.HostForcedPause.HasValue)
				{
					LazyManager<TimeManager>.Current.ForcedPause = false;
				}
			}
			finally
			{
				TimeSyncState.ApplyingFromNetwork = false;
			}
			MpLog.Info("LINK-RECOVERED: заморозка снята — хост отвечает");
		}
		catch (Exception ex)
		{
			MpLog.Error($"UnfreezeAfterHostReturn: {ex.Message}");
		}
	}
}
