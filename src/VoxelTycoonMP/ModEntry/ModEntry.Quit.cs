using System;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.UI.Windows;
using VoxelTycoon.Utils;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Жёсткий выход: хост перед выходом сохраняет партию и штатно закрывает сессию
// (SessionClosing клиентам, resume-слот, чистка); при сбое чекпоинта показывает выбор
// «Повторить / Выйти без сохранения / Остаться». Клиент перед выходом шлёт PlayerLeaving,
// чтобы хост не ждал его 120 секунд. Закрытие окна идёт через Application.wantsToQuit,
// игровое «Выход» — через Helper.Quit.
public partial class ModEntry
{
	private bool _quitHooksReady;

	private bool _quitCloseInProgress;

	private bool _quitFailureDialogOpen;

	private int _quitFailureAction;

	private bool _forceQuit;

	private bool _clientQuitSent;

	private bool OnApplicationWantsToQuit()
	{
		if (HostSessionActive())
		{
			bool allowed = CloseHostBeforeQuit();
			if (!allowed)
			{
				RestoreWindowAfterFailedQuit();
			}
			return allowed;
		}
		if (ClientSessionActive())
		{
			SendClientLeavingBeforeQuit();
		}
		return true;
	}

	// Prefix Helper.Quit: true — пускать игровой выход, false — оставить игру открытой.
	internal static bool CanQuitApplication()
	{
		ModEntry instance = _instance;
		if (instance == null)
		{
			return true;
		}
		if (HostSessionActive())
		{
			return instance.CloseHostBeforeQuit();
		}
		if (ClientSessionActive())
		{
			instance.SendClientLeavingBeforeQuit();
		}
		return true;
	}

	private static bool HostSessionActive()
	{
		return SessionController.Role == SessionRole.Host && Net != null && Net.IsActive && Net.IsHost;
	}

	private static bool ClientSessionActive()
	{
		return SessionController.Role == SessionRole.Client && Net != null && Net.IsActive && !Net.IsHost;
	}

	private bool CloseHostBeforeQuit()
	{
		if (_forceQuit)
		{
			return true;
		}
		if (_quitCloseInProgress)
		{
			return false;
		}
		_quitCloseInProgress = true;
		try
		{
			if (MpTaint.Active || ModeMigration.RollbackPending)
			{
				// из испорченного мира или после отката смены режима чекпоинт писал бы
				// поверх оригинала: предлагаем выбор, но не сохраняем автоматически
				MpLog.Error("HOST-QUIT: refused — checkpoint is unsafe (taint or pending rollback)");
				ShowQuitFailureDialog(canRetry: false);
				return false;
			}
			// Сначала пробуем записать сейв, НЕ разбирая хостинг: при сбое игра остаётся
			// хостом, и «Повторить» действительно повторяет сохранение. Только после
			// успеха закрываем сессию без второго чекпоинта.
			if (!TryCheckpointBeforeQuit())
			{
				MpLog.Error("HOST-QUIT: checkpoint failed — application stays open");
				ShowQuitFailureDialog();
				return false;
			}
			MpLog.Info("HOST-QUIT: closing hosting before exit");
			EndHosting(taintedWorld: false, worldSwitch: true, skipCheckpoint: true);
			return true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"HOST-QUIT: EndHosting failed: {ex.Message}");
			ShowQuitFailureDialog();
			return false;
		}
		finally
		{
			_quitCloseInProgress = false;
		}
	}

	private bool TryCheckpointBeforeQuit()
	{
		try
		{
			return _saveSync?.SaveWorldForClient() == true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"HOST-QUIT: checkpoint failed: {ex.Message}");
			return false;
		}
	}

	private void ShowQuitFailureDialog(bool canRetry = true)
	{
		if (_quitFailureDialogOpen)
		{
			return;
		}
		_quitFailureDialogOpen = true;
		_quitFailureAction = 0;
		MultiplayerState.PendingNotice = null;
		try
		{
			string body = canRetry ? MpStrings.Get("mp_confirm_save_failed_body") : MpStrings.Get("mp_quit_unsafe_prompt");
			MpConfirmDialogs.ShowSaveFailed(canRetry, body,
				() =>
				{
					_quitFailureAction = 1;
				},
				() =>
				{
					_quitFailureAction = 2;
				},
				() =>
			{
				_quitFailureDialogOpen = false;
				int action = _quitFailureAction;
				_quitFailureAction = 0;
				if (action == 1)
				{
					// закрытый диалог + следующий кадр: Helper.Quit снова пройдёт через
					// CloseHostBeforeQuit и повторит сейв; при сбое покажет диалог заново
					MultiplayerState.RunOnMainThread(() => Helper.Quit());
				}
				else if (action == 2)
				{
					MultiplayerState.RunOnMainThread(QuitWithoutSaving);
				}
			});
		}
		catch (Exception ex)
		{
			_quitFailureDialogOpen = false;
			MpLog.Error($"HOST-QUIT: failure dialog failed: {ex.Message}");
			MultiplayerState.PendingNotice = MpStrings.Get("mp_party_save_failed");
		}
	}

	private void QuitWithoutSaving()
	{
		MpLog.Info("HOST-QUIT: user chose exit without saving");
		_forceQuit = true;
		try
		{
			if (HostSessionActive())
			{
				EndHosting(taintedWorld: MpTaint.Active, worldSwitch: true, skipCheckpoint: true);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"HOST-QUIT: close without saving failed: {ex.Message}");
		}
		Helper.Quit();
	}

	private void SendClientLeavingBeforeQuit()
	{
		if (_clientQuitSent)
		{
			return;
		}
		_clientQuitSent = true;
		try
		{
			if (Net != null && Net.IsActive && !Net.IsHost)
			{
				// SendBeforeStop ждёт постановки кадра в транспорт до 2 с; без него
				// хост видел бы обрыв и держал паузу ожидания 120 секунд.
				Net.SendBeforeStop(0, MpJson.Serialize(new NetMessage
				{
					Type = MsgType.PlayerLeaving,
					PlayerName = MpSettings.DisplayName
				}));
				MpLog.Info("CLIENT-QUIT: PlayerLeaving sent before exit");
				Net.Stop();
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"CLIENT-QUIT: PlayerLeaving failed: {ex.Message}");
		}
	}

	private static void RestoreWindowAfterFailedQuit()
	{
		try
		{
			// MainMenuController на wantsToQuit уже спрятал окно (ShowWindow(..., 0));
			// при отменённом выходе возвращаем его, иначе игра осталась бы без окна
			Win32API.ShowWindow(Win32API.WindowHandle.handle, 5);
		}
		catch (Exception ex)
		{
			MpLog.Error($"HOST-QUIT: restore window failed: {ex.Message}");
			MultiplayerState.PendingNotice = MpStrings.Get("mp_party_save_failed");
		}
	}
}
