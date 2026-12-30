using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Сохранение партии по кнопке, по таймеру и по просьбе гостя: диалоги хоста, их очередь и троттлинг.
internal static class SaveRequests
{
	private sealed class State
	{
		public readonly Dictionary<int, (float SaveAt, float CopyAt)> RequestAt = new();

		public readonly HashSet<int> DialogOpenFor = new();

		public readonly Dictionary<int, Queue<bool>> Queue = new();

		public readonly Dictionary<int, bool> DialogFreshCopy = new();
	}

	private static readonly SessionData<State> World = new();

	private static Dictionary<int, (float SaveAt, float CopyAt)> _saveRequestAt => World.Current.RequestAt;

	private static HashSet<int> _saveDialogOpenFor => World.Current.DialogOpenFor;

	private static Dictionary<int, Queue<bool>> _saveRequestQueue => World.Current.Queue;

	private static Dictionary<int, bool> _saveDialogFreshCopy => World.Current.DialogFreshCopy;

	private static NetSession Net => ModEntry.Net;

	private static SaveSync _saveSync => ModEntry.HostSaveSync;

	private static SaveSync HostSaveSync => ModEntry.HostSaveSync;

	private static void NotifyStatic(string message)
	{
		ModEntry.NotifyStatic(message);
	}

	// Новый мир в той же сессии: открытый у хоста диалог остаётся на экране, поэтому
	// отметка о нём не снимается, иначе второй запрос открыл бы диалог поверх первого
	internal static void OnNewWorld()
	{
		_saveRequestAt.Clear();
		_saveRequestQueue.Clear();
		_saveDialogFreshCopy.Clear();
	}

	// Гость отключился: его отложенные запросы показывать некому
	internal static void ForgetPeer(int peerKey)
	{
		_saveRequestQueue.Remove(peerKey);
	}

	public static void HostSaveNow(NetMessage request = null, int requesterPeerKey = 0)
	{
		if (Net == null || !Net.IsHost || MpTaint.Active)
		{
			return;
		}
		// Сначала показываем «Сохранение партии…» и даём кадру отрисоваться; сама
		// сериализация игры всё равно синхронна (~1 с), но становится понятной паузой.
		MpCornerNotifications.ShowSaving();
		MultiplayerState.RunOnMainThread(() =>
		{
			try
			{
				HostSaveNowCore(request, requesterPeerKey);
			}
			finally
			{
				MpCornerNotifications.HideSaving();
			}
		});
	}

	private static void HostSaveNowCore(NetMessage request = null, int requesterPeerKey = 0)
	{
		try
		{
			if (Net == null || !Net.IsHost)
			{
				return;
			}
			if (MpTaint.Active)
			{
				MpLog.Info("HostSaveNow skipped: tainted world must not overwrite the party slot");
				return;
			}
			if (Net.HasAudience())
			{
				try
				{
					float previousTimeScale = 1f;
					try
					{
						previousTimeScale = LazyManager<TimeManager>.Current.TimeScale;
						if (previousTimeScale <= 0f)
						{
							previousTimeScale = 1f;
						}
					}
					catch (Exception ex)
					{
						MpLog.Dbg($"ModEntry.HostSaveNow failed (#2): {ex.Message}");
					}
					Net.Broadcast(MpJson.Serialize(new NetMessage
					{
						Type = MsgType.TimeSync,
						ForcedPause = true,
						TimeScale = previousTimeScale,
						PlayerName = "autosave_start"
					}));
				}
				catch (Exception pauseBroadcastError)
				{
					MpLog.Dbg($"ModEntry.HostSaveNow failed near Net.Broadcast (#2): {pauseBroadcastError.Message}");
				}
			}
			// «autosave_done» ниже должен уйти даже при провале записи: иначе клиенты остаются
			// в ForcedPause от «autosave_start» до ближайшего heartbeat TimeSync (раз в 3 с)
			Exception saveWriteError = null;
			bool worldSaved = false;
			try
			{
				worldSaved = _saveSync?.SaveWorldForClient(request, requesterPeerKey) ?? false;
			}
			catch (Exception ex)
			{
				saveWriteError = ex;
			}
			if (Net.HasAudience())
			{
				try
				{
					float currentTimeScale = 1f;
					bool hostForcedPause = false;
					try
					{
						var timeManager = LazyManager<TimeManager>.Current;
						currentTimeScale = timeManager.TimeScale;
						hostForcedPause = timeManager.ForcedPause;
						if (currentTimeScale <= 0f)
						{
							currentTimeScale = 1f;
						}
					}
					catch (Exception timeScaleError)
					{
						MpLog.Dbg($"ModEntry.HostSaveNow failed: {timeScaleError.Message}");
					}
					// снимаем только паузу автосейва: захардкоженный false снимал и собственную
					// паузу хоста у всех клиентов до ближайшего heartbeat TimeSync
					Net.Broadcast(MpJson.Serialize(new NetMessage
					{
						Type = MsgType.TimeSync,
						ForcedPause = hostForcedPause,
						TimeScale = currentTimeScale,
						PlayerName = "autosave_done"
					}));
				}
				catch (Exception resumeBroadcastError)
				{
					MpLog.Dbg($"ModEntry.HostSaveNow failed near Net.Broadcast: {resumeBroadcastError.Message}");
				}
			}
			if (saveWriteError != null)
			{
				// лог тот же, что во внешнем catch, но уже ПОСЛЕ рассылки «autosave_done»;
				// уведомление «партия сохранена» при провале не показываем
				MpLog.Error($"HostSaveNow failed: {saveWriteError.Message}");
				return;
			}
			// сбой записи сейва гости видят по HostSaveResult, а хост раньше видел «Партия сохранена.»
			NotifyStatic(MpStrings.Get(worldSaved ? "mp_party_saved" : "mp_party_save_failed"));
		}
		catch (Exception saveError)
		{
			MpLog.Error($"HostSaveNow failed: {saveError.Message}");
		}
	}

	public static void RequestHostSave(bool freshCopy = false)
	{
		try
		{
			if (Net != null && !Net.IsHost && Net.IsActive)
			{
				if (!Net.IsConnected)
				{
					NotifyStatic(MpStrings.Get("mp_link_lost"));
					return;
				}
				if (!MpMeta.Current.AcceptSaveRequests)
				{
					NotifyStatic(MpStrings.Get("mp_host_disabled_save"));
					return;
				}
				SaveSync saveSync = HostSaveSync;
				if (saveSync == null)
				{
					return;
				}
				if (!saveSync.TryBeginClientSaveRequest(freshCopy, out int waitSeconds))
				{
					NotifyStatic(MpStrings.Get("mp_save_request_cooldown", waitSeconds));
					return;
				}
				Net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.SaveRequestFromClient,
					PlayerName = MpSettings.DisplayName,
					SaveFreshCopy = freshCopy
				}));
				NotifyStatic(MpStrings.Get(freshCopy ? "mp_save_copy_request_sent" : "mp_save_request_sent"));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"RequestHostSave failed: {ex.Message}");
		}
	}

	// Приём запросов сохранения — правило партии вне прав: достаточно сохранить
	// Current-правила и разослать PartyRules. Клиентский запрос всё равно проходит
	// через диалог подтверждения хоста.
	public static void SetAcceptSaveRequests(bool enabled)
	{
		try
		{
			if (Net == null || !Net.IsActive || !Net.IsHost)
			{
				return;
			}
			// Сначала выравниваем кэш меты на текущий слот: SaveCurrentRules иначе
			// подхватил бы файл, записанный автосейвом в другой слот, и отбросил новое
			// значение AcceptSaveRequests (тот же порядок, что у смены режима).
			string saveFilename = Permissions.MetaSaveFilename;
			if (!string.IsNullOrEmpty(saveFilename))
			{
				MpMeta.LoadOrCreate(saveFilename);
			}
			MpMeta.Current.AcceptSaveRequests = enabled;
			if (!string.IsNullOrEmpty(saveFilename) && !MpMeta.SaveCurrentRules(saveFilename))
			{
				NotifyStatic(MpStrings.Get("mp_rules_save_failed"));
			}
			Net.Broadcast(MpJson.Serialize(MpMeta.ToMessage()));
		}
		catch (Exception ex)
		{
			MpLog.Error($"SetAcceptSaveRequests failed: {ex.Message}");
		}
	}

	internal static void HandleClientSaveRequest(NetMessage msg, int senderPeerKey)
	{
		if (!ModEntry.IsRunning)
		{
			DeclineClientSaveRequest(msg, senderPeerKey, SaveSync.HostBusyReason);
			return;
		}
		if (!MpMeta.Current.AcceptSaveRequests)
		{
			DeclineClientSaveRequest(msg, senderPeerKey, SaveSync.HostDeclinedReason);
			return;
		}
		if (!TryBeginSaveRequest(senderPeerKey, msg.SaveFreshCopy))
		{
			DeclineClientSaveRequest(msg, senderPeerKey, SaveSync.HostBusyReason);
			return;
		}
		if (_saveDialogOpenFor.Contains(senderPeerKey))
		{
			// Второй вид запроса от того же пира не теряем: показываем его диалог
			// после закрытия текущего (порядок save → copy и copy → save).
			Queue<bool> queue;
			if (!_saveRequestQueue.TryGetValue(senderPeerKey, out queue))
			{
				queue = new Queue<bool>();
				_saveRequestQueue[senderPeerKey] = queue;
			}
			bool current;
			if ((_saveDialogFreshCopy.TryGetValue(senderPeerKey, out current) && current == msg.SaveFreshCopy)
				|| queue.Contains(msg.SaveFreshCopy))
			{
				DeclineClientSaveRequest(msg, senderPeerKey, SaveSync.HostBusyReason);
				return;
			}
			queue.Enqueue(msg.SaveFreshCopy);
			MpLog.Info($"SaveRequest: queued {(msg.SaveFreshCopy ? "copy" : "save")} for peer {senderPeerKey} behind the open dialog");
			return;
		}
		ShowSaveRequestDialog(msg, senderPeerKey);
	}

	private static void ShowSaveRequestDialog(NetMessage msg, int senderPeerKey)
	{
		// Резервируем пира ДО RunOnMainThread: если save и copy пришли в одном
		// дренаже Inbox, иначе оба увидели бы пустой _saveDialogOpenFor и открыли
		// два диалога поверх друг друга вместо очереди.
		_saveDialogOpenFor.Add(senderPeerKey);
		_saveDialogFreshCopy[senderPeerKey] = msg.SaveFreshCopy;
		try
		{
			int playerId = OperationStreams.PlayerIdOf(senderPeerKey);
			string who = PlayerRegistry.NameOf(playerId);
			MultiplayerState.RunOnMainThread(() =>
			{
				try
				{
					bool answered = false;
					Action closed = () =>
					{
						_saveDialogOpenFor.Remove(senderPeerKey);
						_saveDialogFreshCopy.Remove(senderPeerKey);
						// Закрытие по Esc/оверлею — тоже отказ: клиент не должен молча
						// ждать ответа, а его копийный таймаут так и не стартовал бы.
						if (!answered)
						{
							DeclineClientSaveRequest(msg, senderPeerKey, SaveSync.HostDeclinedReason);
						}
						ShowNextQueuedSaveRequest(senderPeerKey);
					};
					Action save = () =>
					{
						answered = true;
						HostSaveNow(new NetMessage
						{
							Type = MsgType.SaveRequestFromClient,
							SaveFreshCopy = false
						}, senderPeerKey);
					};
					Action saveCopy = () =>
					{
						answered = true;
						HostSaveNow(new NetMessage
						{
							Type = MsgType.SaveRequestFromClient,
							SaveFreshCopy = true
						}, senderPeerKey);
					};
					Action decline = () =>
					{
						answered = true;
						DeclineClientSaveRequest(msg, senderPeerKey, SaveSync.HostDeclinedReason);
					};
					MpCornerNotifications.ShowSaveRequest(who, save, saveCopy, decline, closed);
				}
				catch (Exception dialogError)
				{
					_saveDialogOpenFor.Remove(senderPeerKey);
					_saveDialogFreshCopy.Remove(senderPeerKey);
					MpLog.Error($"Save request dialog failed: {dialogError.Message}");
					DeclineClientSaveRequest(msg, senderPeerKey, SaveSync.HostBusyReason);
					DeclineQueuedSaveRequests(senderPeerKey);
				}
			});
		}
		catch (Exception requestError)
		{
			_saveDialogOpenFor.Remove(senderPeerKey);
			_saveDialogFreshCopy.Remove(senderPeerKey);
			MpLog.Error($"HandleClientSaveRequest failed: {requestError.Message}");
			DeclineClientSaveRequest(msg, senderPeerKey, SaveSync.HostBusyReason);
			DeclineQueuedSaveRequests(senderPeerKey);
		}
	}

	private static void DeclineQueuedSaveRequests(int senderPeerKey)
	{
		Queue<bool> queue;
		if (!_saveRequestQueue.TryGetValue(senderPeerKey, out queue))
		{
			return;
		}
		_saveRequestQueue.Remove(senderPeerKey);
		while (queue.Count > 0)
		{
			DeclineClientSaveRequest(new NetMessage
			{
				Type = MsgType.SaveRequestFromClient,
				SaveFreshCopy = queue.Dequeue()
			}, senderPeerKey, SaveSync.HostBusyReason);
		}
	}

	private static void ShowNextQueuedSaveRequest(int senderPeerKey)
	{
		if (SessionController.Role != SessionRole.Host || SessionController.State != SessionState.Hosting)
		{
			_saveRequestQueue.Remove(senderPeerKey);
			return;
		}
		Queue<bool> queue;
		if (!_saveRequestQueue.TryGetValue(senderPeerKey, out queue) || queue.Count == 0)
		{
			_saveRequestQueue.Remove(senderPeerKey);
			return;
		}
		bool freshCopy = queue.Dequeue();
		if (queue.Count == 0)
		{
			_saveRequestQueue.Remove(senderPeerKey);
		}
		MpLog.Info($"SaveRequest: showing queued {(freshCopy ? "copy" : "save")} for peer {senderPeerKey}");
		ShowSaveRequestDialog(new NetMessage
		{
			Type = MsgType.SaveRequestFromClient,
			SaveFreshCopy = freshCopy
		}, senderPeerKey);
	}

	private static void DeclineClientSaveRequest(NetMessage msg, int senderPeerKey, string reason)
	{
		try
		{
			// Тот же HostSaveResult, но адресно и с причиной отказа: клиент показывает
			// «хост отклонил запрос» / «хост занят», не путая с ошибкой записи сейва (там Reason пуст).
			NetSession.SendToPeerKey(senderPeerKey, MpJson.Serialize(new NetMessage
			{
				Type = MsgType.HostSaveResult,
				SaveOk = false,
				SaveFreshCopy = msg.SaveFreshCopy,
				Reason = reason
			}));
			MpLog.Info($"SaveRequest: declined by host for peer {senderPeerKey} reason={reason}");
		}
		catch (Exception ex)
		{
			MpLog.Error($"DeclineClientSaveRequest failed: {ex.Message}");
		}
	}

	// Антиспам-учёт запросов: один и тот же пир может подряд попросить обычное
	// сохранение и копию — это два разных действия, троттлим каждый вид отдельно.
	private static bool TryBeginSaveRequest(int senderPeerKey, bool freshCopy)
	{
		try
		{
			float now = Time.unscaledTime;
			if (_saveRequestAt.TryGetValue(senderPeerKey, out var last))
			{
				float lastAt = freshCopy ? last.CopyAt : last.SaveAt;
				if (lastAt > 0f && now - lastAt < 30f)
				{
					MpLog.Info($"SaveRequest: duplicate {(freshCopy ? "copy" : "save")} from peer {senderPeerKey} throttled (30s)");
					return false;
				}
				_saveRequestAt[senderPeerKey] = freshCopy ? (last.SaveAt, now) : (now, last.CopyAt);
			}
			else
			{
				_saveRequestAt[senderPeerKey] = freshCopy ? (0f, now) : (now, 0f);
			}
			return true;
		}
		catch (Exception ex)
		{
			// учёт времени запроса сейва (антиспам): сам запрос обрабатывается независимо
			MpLog.Swallowed("ModEntry.TryBeginSaveRequest: throttle bookkeeping", ex);
			return true;
		}
	}
}
