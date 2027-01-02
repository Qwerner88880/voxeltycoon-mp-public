using System;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Обработчики сообщений сессии: готовность клиента, выход, пинг, время, список игроков, ответы на команды.
internal sealed class SessionMessages
{
	private readonly CursorSync _cursorSync;

	private readonly Func<GuestCatchUp> _guestCatchUpOf;

	private readonly Action<string> _hostDisconnected;

	// создаётся при первом обращении
	private GuestCatchUp _guestCatchUp => _guestCatchUpOf();

	internal SessionMessages(CursorSync cursorSync, Func<GuestCatchUp> guestCatchUp, Action<string> hostDisconnected)
	{
		_cursorSync = cursorSync;
		_guestCatchUpOf = guestCatchUp;
		_hostDisconnected = hostDisconnected;
	}

	// MsgType.OperationResult
	internal void HandleCase_OperationResult(NetMessage msg, int senderPeerKey)
	{
		if (!string.Equals(msg.JoinNonce, MultiplayerState.ClientJoinNonce, StringComparison.Ordinal))
		{
			MpLog.Dbg("ACK with foreign nonce - ignored entirely");
			return;
		}
		if (msg.ActorPlayerId != 0 && MultiplayerState.MyPlayerId != msg.ActorPlayerId)
		{
			MultiplayerState.MyPlayerId = msg.ActorPlayerId;
			MpLog.Info($"Assigned player id by host: {msg.ActorPlayerId}");
		}
		PendingCommands.OnAck(msg.OpSeq, msg.ResultCode, msg.WorldSeq, msg.RejectReason);
		if (msg.WorldSeq > MultiplayerState.ClientWorldSeq)
		{
			MultiplayerState.ClientWorldSeq = msg.WorldSeq;
		}
	}

	// MsgType.TimeSync
	internal void HandleCase_TimeSync(NetMessage msg, int senderPeerKey)
	{
		// хост отправил это до обрыва, а очередь дошла после: он не вернулся. Иначе гость снял бы паузу, закрыл окно
		// переподключения и остался в мире без хоста
		if (MultiplayerState.ClientFrozen && SessionContext.Net is { IsConnected: false })
		{
			MpLog.Dbg("TimeSync of the lost connection - ignored");
			return;
		}
		LostHostPause.UnfreezeAfterHostReturn(ModEntry.Reconnect);
		MpLog.Dbg($"Client applying TimeSync: TimeScale={msg.TimeScale}, ForcedPause={msg.ForcedPause}");
		if (!string.IsNullOrEmpty(msg.WorldInstanceId) && msg.WorldInstanceId != MultiplayerState.ClientWorldInstanceId)
		{
			MpLog.Info(
				$"World instance changed (was {MultiplayerState.ClientWorldInstanceId ?? "<none>"}) — adopting host instance");
			MultiplayerState.ClientWorldInstanceId = msg.WorldInstanceId;
			if (msg.WorldInstanceId != MultiplayerState.WorldInstanceId)
			{
				MpLog.Info(
					$"World instance adopted from host: {msg.WorldInstanceId.Substring(0, Math.Min(8, msg.WorldInstanceId.Length))} (was "
						+ $"{MultiplayerState.WorldInstanceId ?? "<none>"})");
				MultiplayerState.WorldInstanceId = msg.WorldInstanceId;
			}
			// Нумерацию команд здесь НЕ сбрасывать: нумерация — свойство входа, а не мира.
			// К первому TimeSync поток хоста (ключ — JoinNonce) уже может содержать записи
			// гостя: на входе RouteEditSync рассылает снимки расписаний всех загруженных
			// машин (seq 1..N), и сброс счётчика после этого возвращает следующие команды
			// на занятые номера — гейт хоста отвечает ContentMismatch и легитимные правки
			// гибнут (проверено прогоном стенда: после 16 интентов входа rename
			// гостя с seq=1 отвергнут кодом 4). Разрыв «счётчик vs поток» закрыт тем, что
			// ResetClientOpSeq перенесён в ResetIdentity: сброс происходит вместе с nonce
			// на конце сессии — ровно тогда, когда хост снимает и поток
			TimeSyncState.ResetClock();
		}
		TimeSyncState.ApplyFromHost(msg.TimeScale, msg.ForcedPause);
		if (msg.WorldSeq > MultiplayerState.ClientWorldSeq)
		{
			MultiplayerState.ClientWorldSeq = msg.WorldSeq;
		}
		TimeSyncState.ApplyWorldClock(msg.WorldTime, msg.ForceClock);
		TimeSyncState.ApplyLightingFromHost(msg.LightingHour, msg.LightingHold);
		if (msg.ForceClock)
		{
			Permissions.ResetDenialNotice();
		}
		MoneySync.ApplyAuthoritativeMoney(msg);
	}

	// MsgType.OperationSummary
	internal void HandleCase_OperationSummary(NetMessage msg, int senderPeerKey)
	{
		// VT205-06: сводка адресована владельцу nonce. Без сверки любой кадр с чужими
		// seq/исходами (или эхо чужого nonce) закрывал МОИ pending-операции как Applied/Rejected.
		if (!PendingCommands.IsOwnOperationSummary(msg, MultiplayerState.ClientJoinNonce))
		{
			MpLog.Dbg("OperationSummary with foreign nonce — ignored");
			return;
		}
		PendingCommands.OnOperationSummary(msg.SummaryOpSeqs, msg.SummaryOutcomes, msg.SummaryWorldSeqs);
	}

	// MsgType.VersionSync
	internal void HandleCase_VersionSync(NetMessage msg, int senderPeerKey)
	{
		ModEntry.ApplyVersionSnapshots(msg);
		ObjectVersions.ClientApply(msg.VersionKeys, msg.VersionValues);
		try
		{
			PendingCommands.OnVersionsArrived();
		}
		catch (Exception ex)
		{
			// клиент: разблокировка ожидающих команд по версиям; retry-механизм команд повторит
			MpLog.Swallowed("ModEntry.HandleCase_VersionSync: OnVersionsArrived", ex);
		}
	}

	// MsgType.Tainted
	internal void HandleCase_Tainted(NetMessage msg, int senderPeerKey)
	{
		string notice = msg.Reason == MpTaint.TaintKickMarker
			? MpStrings.Get("mp_taint_kick")
			: (string.IsNullOrEmpty(msg.Reason) ? MpStrings.Get("mp_host_restoring") : msg.Reason);
		try
		{
			SessionContext.Net?.Stop();
		}
		catch (Exception ex)
		{
			// остановка сети при TAINT-кике: сессия уже завершается, повторная остановка в teardown
			MpLog.Swallowed("ModEntry.HandleCase_Tainted: Net.Stop", ex);
		}
		SessionController.ResetToSolo("tainted kick");
		// Сцена мира выгружается следующим вызовом; тост в ней не успевает показаться.
		// Причина кика ждёт главное меню (MainMenuEntry.ShowStatus).
		MultiplayerState.PendingNotice = notice;
		Helper.GoToMainMenu();
	}

	// MsgType.SessionClosing
	internal void HandleCase_SessionClosing(NetMessage msg, int senderPeerKey)
	{
		ModEntry._sessionClosedByHost = true;
		_hostDisconnected("mp_host_closed_session");
	}

	// MsgType.PlayerLeaving
	internal void HandleCase_PlayerLeaving(NetMessage msg, int senderPeerKey)
	{
		if (SessionContext.Net.IsHost)
		{
			if (!HostRequestThrottle.Allow(senderPeerKey, HostRequestThrottle.PlayerLeaving, 1f))
			{
				return;
			}
			var peer = HostPeerRegistry.Find(senderPeerKey);
			string recoveryKey = peer?.RecoveryKey ?? "";
			bool lateRecovery = !string.IsNullOrEmpty(recoveryKey)
				&& ModEntry.IsWaitingForLeaver(recoveryKey);
			string leavingName = string.IsNullOrEmpty(peer?.PlayerName) ? "?" : peer.PlayerName;
			HostPeerRegistry.MarkIntentional(senderPeerKey);
			MpLog.Info($"SESSION player leaving: peer {senderPeerKey}");
			try
			{
				int playerId = OperationStreams.PlayerIdOf(senderPeerKey);
				string joinAttemptId = _cursorSync?.AttemptOfPeer(senderPeerKey);
				_cursorSync?.RemovePlayer(playerId, joinAttemptId);
				if (playerId != 0)
				{
					msg.ActorPlayerId = playerId;
					msg.JoinAttemptId = joinAttemptId;
					ModEntry.RelayToOthers(msg, senderPeerKey);
				}
				return;
			}
			catch (Exception swallowed)
			{
				// уход игрока: рассылка другим не критична, реестр ниже почистится
				MpLog.Swallowed("ModEntry.HandleCase_PlayerLeaving near OperationStreams.PlayerIdOf", swallowed);
				return;
			}
			finally
			{
				// даже если рассылка/курсор упали, поздний уход обязан снять паузу
				if (lateRecovery && SessionContext.IsRunning)
				{
					ModEntry.ResolveLateLeave(senderPeerKey, recoveryKey, leavingName);
				}
			}
		}
		try
		{
			_cursorSync?.RemovePlayer(msg.ActorPlayerId, msg.JoinAttemptId);
			return;
		}
		catch (Exception swallowed)
		{
			// уход игрока: забывание курсора — косметика, реестр уже почищен выше
			MpLog.Swallowed("ModEntry.HandleCase_PlayerLeaving near _cursorSync.RemovePlayer", swallowed);
			return;
		}
	}

	// MsgType.Ping
	internal void HandleCase_Ping(NetMessage msg, int senderPeerKey)
	{
		if (SessionContext.Net.IsHost)
		{
			// Клиентский ping и эхо хост-зонда — независимые штатные потоки (оба ~2с);
			// нельзя делить один kind, иначе при совпадении фаз один из них теряется.
			int kind = msg.CursorSeq < 0 ? HostRequestThrottle.PingProbeEcho : HostRequestThrottle.Ping;
			if (!HostRequestThrottle.Allow(senderPeerKey, kind, 0.5f))
			{
				return;
			}
			PingSync.HandlePingOnHost(msg, senderPeerKey);
		}
		else if (msg.CursorSeq < 0)
		{
			SessionContext.Net.SendToHost(MpJson.Serialize(msg));
		}
		else
		{
			PingSync.HandlePongOnClient(msg);
		}
	}

	// MsgType.PlayersSync
	internal void HandleCase_PlayersSync(NetMessage msg, int senderPeerKey)
	{
		PlayerRegistry.ApplyOnClient(msg);
		try
		{
			if (msg.PlayerAttempts == null || msg.PlayerIds == null)
			{
				return;
			}
			for (int i = 0; i < msg.PlayerAttempts.Length && i < msg.PlayerIds.Length; i++)
			{
				if (msg.PlayerIds[i] != 0 && !string.IsNullOrEmpty(msg.PlayerAttempts[i]))
				{
					_cursorSync?.NoteConfirmedAttempt(msg.PlayerIds[i], msg.PlayerAttempts[i]);
				}
			}
			return;
		}
		catch (Exception swallowed)
		{
			// клиент: список игроков для окон; следующий PlayersSync переприменит
			MpLog.Swallowed("ModEntry.HandleCase_PlayersSync", swallowed);
			return;
		}
	}

	// MsgType.PartyRules
	internal void HandleCase_PartyRules(NetMessage msg, int senderPeerKey)
	{
		MpMeta.ApplyOnClient(msg);
	}

	// MsgType.SaveRequestFromClient
	internal void HandleCase_SaveRequestFromClient(NetMessage msg, int senderPeerKey)
	{
		if (SessionContext.Net.IsHost)
		{
			SaveRequests.HandleClientSaveRequest(msg, senderPeerKey);
		}
	}

	// MsgType.DependencyQuery
	internal void HandleCase_DependencyQuery(NetMessage msg, int senderPeerKey)
	{
		if (SessionContext.Net.IsHost)
		{
			HostDependencyAnswers.Answer(msg, senderPeerKey);
		}
	}

	// MsgType.DependencyStatus
	internal void HandleCase_DependencyStatus(NetMessage msg, int senderPeerKey)
	{
		DependencyWaits.HandleStatus(msg);
	}

	// MsgType.OutcomeQuery
	internal void HandleCase_OutcomeQuery(NetMessage msg, int senderPeerKey)
	{
		if (SessionContext.Net.IsHost)
		{
			if (!HostRequestThrottle.Allow(senderPeerKey, HostRequestThrottle.OutcomeQuery, 1f))
			{
				return;
			}
			// VT205-06: nonce в запросе — публичное/client-управляемое поле. Сводку
			// отдаём ТОЛЬКО по каноническому nonce пира (HostPeerRegistry): чужой
			// nonce в OutcomeQuery больше не открывает историю исходов жертвы.
			string conditionalPeerNonce = HostPeerRegistry.Find(senderPeerKey)?.JoinNonce;
			if (string.IsNullOrEmpty(conditionalPeerNonce))
			{
				MpLog.Info($"OUTCOME-QUERY from peer {senderPeerKey} rejected — no registered peer nonce");
				return;
			}
			if (!string.Equals(msg.JoinNonce ?? "", conditionalPeerNonce, StringComparison.Ordinal))
			{
				MpLog.Info($"OUTCOME-QUERY from peer {senderPeerKey} carried a foreign nonce — using canonical peer nonce");
			}
			MpLog.Info($"OUTCOME-QUERY from peer {senderPeerKey}");
			OperationOutcomes.SendSummary(senderPeerKey);
		}
	}

	// MsgType.ClientReady
	internal void HandleCase_ClientReady(NetMessage msg, int senderPeerKey)
	{
		if (SessionContext.Net.IsHost)
		{
			// ClientReady гонит полный ресинк мира (OnClientReady -> ResyncWorldFor с
			// бродкастом всем участникам) и раньше не имел ни гейта допуска, ни дедупликации:
			// любой подключённый пир мог слать его повторно. Допуск — пир прошёл Hello
			// (зарегистрирован в PlayerRegistry); повтор от уже Playing пира — дубль, игнор
			// (после ре-джойна по живому соединению HostAddPeer снова ставит Joining —
			// легальный повторный ClientReady проходит).
			if (PlayerRegistry.PlayerIdOfPeer(senderPeerKey) == 0)
			{
				MpLog.Info($"CLIENT-READY: peer {senderPeerKey} не прошёл Hello — полный ресинк не запускаем");
				return;
			}
			if (PlayerRegistry.PeerKeysInState(PlayerRegistry.PlayerState.Playing).Contains(senderPeerKey))
			{
				MpLog.Info($"CLIENT-READY: peer {senderPeerKey} уже Playing — повторный полный ресинк не запускаем");
				return;
			}
			PlayerRegistry.HostSetState(senderPeerKey, PlayerRegistry.PlayerState.Playing);
			_guestCatchUp.OnClientReady(senderPeerKey);
			try
			{
				StatsSync.SendFullSnapshotToPeer(senderPeerKey);
			}
			catch (Exception ex)
			{
				// полный снимок статистики новому клиенту: окна запросят точечные StatsRequest сами
				MpLog.Swallowed("ModEntry.HandleCase_ClientReady: full stats snapshot", ex);
			}
			try
			{
				WorldStateSync.SendFullSnapshotToAll();
				return;
			}
			catch (Exception swallowed)
			{
				// хост: заключительные шаги готовности клиента; джойн уже завершён, недостающие синки доедут периодикой
				MpLog.Swallowed("ModEntry.HandleCase_ClientReady", swallowed);
				return;
			}
		}
	}

	// MsgType.CompanyAssignment
	internal void HandleCase_CompanyAssignment(NetMessage msg, int senderPeerKey)
	{
		CompanyClient.ApplyAssignment(msg);
	}

	// MsgType.ActionDenied
	internal void HandleCase_ActionDenied(NetMessage msg, int senderPeerKey)
	{
		// квитанция отказа для некомандных типов: сам отказ уже применён хостом,
		// здесь только объяснение игроку (для командных типов причину несёт ack).
		// Троттлинг 3с: drag-размещение даёт пачку отказов на сегмент
		if (Time.unscaledTime >= ModEntry._nextActionDeniedToastAt)
		{
			ModEntry._nextActionDeniedToastAt = Time.unscaledTime + 3f;
			MpToasts.Show(MpStrings.Get("mp_action_denied_reason", MpStrings.Reason(msg.Reason)));
		}
	}

	// MsgType.PermissionSync
	internal void HandleCase_PermissionSync(NetMessage msg, int senderPeerKey)
	{
		Permissions.Apply(msg);
		MpLog.Info(
			$"Permissions updated: buildings={msg.PermBuildings}, tracks={msg.PermTracks}, "
				+ $"demolish={msg.PermDemolish}, vehicles={msg.PermVehicles}");
	}
}
