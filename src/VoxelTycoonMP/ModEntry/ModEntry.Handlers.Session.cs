using System;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;
// Обработчики сообщений сессии: вход (Hello), готовность клиента, выход, пинг, время, список игроков, ответы на команды.
public partial class ModEntry
{
	private static float _nextActionDeniedToastAt;

	/// <summary>Гость: хост не пустил из-за версий. Обе пары версий — в строке статуса и в окне;
	/// зовут и поток pump (вход из меню), и главный поток (переподключение).</summary>
	internal static void ShowVersionRefusal(NetMessage msg)
	{
		var own = SideVersions.Own;
		var host = SideVersions.Of(msg);
		SaveSync.NoteHostVersions(msg);
		MultiplayerState.StatusText = SideVersions.RefusalText(own, host);
		MpLog.Error($"Host rejected: version/build mismatch (host proto={msg.ProtocolVersion} build={msg.BuildId ?? "?"} "
			+ $"game={msg.GameVersion ?? "?"}, ours {MpLog.Version}/{MpLog.BuildId}/{own.Game})");
		MultiplayerState.RunOnMainThread(() => MpConfirmDialogs.ShowVersionMismatch(own, host));
	}

	// MsgType.VersionMismatch
	private void HandleCase_VersionMismatch(NetMessage msg, int senderPeerKey)
	{
		// только от хоста (ToClient в таблице): иначе любой клиент одним сообщением
		// делал хосту Net.Stop() — сессия закрывалась для всех
		ShowVersionRefusal(msg);
		try
		{
			Net.Stop();
			return;
		}
		catch (Exception swallowed)
		{
			// кик по версии протокола: Net.Stop выше уже выполнен, состояние мира не затрагивается
			MpLog.Swallowed("ModEntry.HandleCase_VersionMismatch", swallowed);
			return;
		}
	}

	// MsgType.AdmissionDenied
	private void HandleCase_AdmissionDenied(NetMessage msg, int senderPeerKey)
	{
		// только от хоста (см. VersionMismatch)
		MultiplayerState.StatusText = MpStrings.Reason(msg.Reason);
		MpLog.Error($"Host rejected admission: {msg.Reason}");
		try
		{
			Net.Stop();
			return;
		}
		catch (Exception swallowed)
		{
			// отказ во входе: Net.Stop выше уже выполнен, состояние мира не затрагивается
			MpLog.Swallowed("ModEntry.HandleCase_AdmissionDenied", swallowed);
			return;
		}
	}

	/// <summary>Повторный Hello того же соединения перезапускает весь вход: полный сейв мира
	/// (фриз), 13 МБ заново, окно входа. Законный случай — реджойн ReconnectDriver по ещё
	/// живому соединению: он всегда с НОВЫМ JoinNonce и не чаще раза в 15 с. Поэтому:
	/// тот же nonce = дубль (игнор), новый nonce — не чаще раза в 10 с на пира.</summary>
	internal static bool IsRepeatedHello(NetMessage msg, int senderPeerKey, bool applyRateLimit)
	{
		var peerState = HostPeerRegistry.Find(senderPeerKey);
		if (peerState == null)
		{
			return false;
		}
		if (string.Equals(peerState.JoinNonce ?? "", msg.JoinNonce ?? "", StringComparison.Ordinal))
		{
			MpLog.Info($"HELLO-REPEAT: peer {senderPeerKey} — дубль (тот же nonce), игнор");
			return true;
		}
		if (applyRateLimit && !HostRequestThrottle.Allow(senderPeerKey, HostRequestThrottle.Rejoin, 10f))
		{
			return true;
		}
		MpLog.Info($"HELLO-REJOIN: peer {senderPeerKey} — новый вход по живому соединению");
		return false;
	}

	private const int MaxHelloPlayerNameLength = 64;

	private const int MaxHelloIdentityGuidLength = 64;

	private const int MaxHelloJoinNonceLength = 128;

	private const int MaxHelloJoinAttemptLength = 128;

	private static bool SanitizeHelloFields(NetMessage msg, int senderPeerKey)
	{
		if (!string.IsNullOrEmpty(msg.JoinNonce) && msg.JoinNonce.Length > MaxHelloJoinNonceLength
			|| !string.IsNullOrEmpty(msg.JoinAttemptId) && msg.JoinAttemptId.Length > MaxHelloJoinAttemptLength)
		{
			MpLog.Info($"HELLO-DENIED: peer {senderPeerKey} nonce/attempt too long");
			return false;
		}
		if (string.IsNullOrEmpty(msg.PlayerIdentityGuid)
			|| msg.PlayerIdentityGuid.Length > MaxHelloIdentityGuidLength
			|| !Guid.TryParseExact(msg.PlayerIdentityGuid, "N", out _))
		{
			if (!string.IsNullOrEmpty(msg.PlayerIdentityGuid))
			{
				MpLog.Info($"HELLO-DENIED: peer {senderPeerKey} invalid PlayerIdentityGuid — fresh identity will be issued");
			}
			// Один GUID на весь вход: HostAddPeer/RegisterPeer и последующий
			// SaveSync.AssignCompanyOnJoin должны видеть одну личность, а не
			// два разных случайных GUID при пустой/невалидной заявке.
			msg.PlayerIdentityGuid = Guid.NewGuid().ToString("N");
		}
		if (!string.IsNullOrEmpty(msg.PlayerName))
		{
			msg.PlayerName = MpUi.Sanitize(msg.PlayerName, MaxHelloPlayerNameLength)
				.Replace("<", "").Replace(">", "").Trim();
		}
		return true;
	}

	// VT205-02: dedup Recovering-слота ТОЛЬКО по подтверждённой личности и только после
	// допуска (вызывается из AdmitHostPeer — после Steam-auth + whitelist/capacity).
	// RecoveryKey слота снят при обрыве из подтверждённых данных (s:<steamId> / g:<guid>),
	// поэтому заявленный в Hello GUID сам по себе больше ничего не снимает.
	private static void DeduplicateRecoveringPeersForHello(string resolvedIdentityGuid, ulong verifiedSteamId, string playerName)
	{
		try
		{
			if (string.IsNullOrEmpty(resolvedIdentityGuid) && verifiedSteamId == 0)
			{
				return;
			}
			foreach (int recoveringPeerKey in PlayerRegistry.PeerKeysInState(PlayerRegistry.PlayerState.Recovering))
			{
				var recovering = HostPeerRegistry.Find(recoveringPeerKey);
				string recoveryKey = recovering?.RecoveryKey ?? "";
				bool sameIdentity = false;
				if (verifiedSteamId != 0)
				{
					sameIdentity = string.Equals(recoveryKey, "s:" + verifiedSteamId, StringComparison.Ordinal);
				}
				else if (!string.IsNullOrEmpty(resolvedIdentityGuid))
				{
					sameIdentity = string.Equals(recoveryKey, "g:" + resolvedIdentityGuid, StringComparison.Ordinal);
				}
				if (!sameIdentity && string.IsNullOrEmpty(recoveryKey))
				{
					// Слот без RecoveryKey: только подтверждённые поля, без заявки из Hello.
					ulong recoveringSteamId = SteamIdentityRegistry.SteamIdOf(recoveringPeerKey);
					if (verifiedSteamId != 0)
					{
						sameIdentity = recoveringSteamId == verifiedSteamId;
					}
					else if (recoveringSteamId == 0)
					{
						sameIdentity = string.Equals(PlayerRegistry.IdentityGuidOfPeer(recoveringPeerKey),
							resolvedIdentityGuid, StringComparison.Ordinal);
					}
				}
				if (!sameIdentity)
				{
					continue;
				}
				MpLog.Info(
					$"HELLO-DEDUP: снимаю Recovering-слот {recoveringPeerKey} (игрок "
						+ $"'{playerName ?? "?"}' заходит заново)");
				HostPeerRegistry.DropReplay(recoveringPeerKey);
				HostPeerRegistry.Remove(recoveringPeerKey);
				PlayerRegistry.HostRemovePeer(recoveringPeerKey);
				ForgetOperationStream(recoveringPeerKey);
			}
		}
		catch (Exception dedupError)
		{
			MpLog.Swallowed("ModEntry.DeduplicateRecoveringPeersForHello", dedupError);
		}
	}

	/// <summary>Хост: единственная точка регистрации пира по Hello — поток операций,
	/// PlayerId, ростер, dedup Recovering-слота и OperationSummary. Вызывается из
	/// SaveSync.OnClientJoined ПОСЛЕ Steam-auth и проверок whitelist/capacity (VT205-02):
	/// до этого Hello не создаёт ни потока, ни записи ростера и не трогает чужой слот.</summary>
	internal static bool AdmitHostPeer(int peerKey, NetMessage msg)
	{
		if (peerKey == 0 || msg == null)
		{
			return false;
		}
		ulong steamId = NetSession.PeerSteamIdOf(peerKey);
		string resolvedIdentityGuid = SteamIdentityRegistry.ResolvedIdentityGuid(msg, peerKey);
		if (!OperationStreams.RegisterPeer(peerKey, msg.JoinNonce, steamId, resolvedIdentityGuid))
		{
			MpLog.Error($"In-game Hello denied: peer {peerKey} could not establish an operation stream");
			NetSession.DisconnectPeer(peerKey, "operation_stream_denied");
			return false;
		}
		int playerId = OperationStreams.PlayerIdOf(peerKey);
		if (playerId != 0)
		{
			ulong verifiedSteamId = SteamIdentityRegistry.SteamIdOf(peerKey);
			DeduplicateRecoveringPeersForHello(resolvedIdentityGuid, verifiedSteamId, msg.PlayerName);
			PlayerRegistry.HostAddPeer(peerKey, playerId, msg.PlayerName, null, resolvedIdentityGuid);
			OperationOutcomes.SendSummary(peerKey);
			try
			{
				var cursorSync = _instance?._cursorSync;
				cursorSync?.NoteConfirmedAttempt(playerId, msg.JoinAttemptId);
				cursorSync?.NotePeerAttempt(peerKey, msg.JoinAttemptId);
			}
			catch (Exception helloError)
			{
				// запись попытки входа для коллапса курсоров: на сам вход не влияет
				MpLog.Swallowed("ModEntry.AdmitHostPeer: cursor attempt", helloError);
			}
		}
		return true;
	}

	// MsgType.Hello
	private void HandleCase_Hello(NetMessage msg, int senderPeerKey)
	{
		if (Net.IsHost && !SanitizeHelloFields(msg, senderPeerKey))
		{
			return;
		}
		// VT205-02: throttle ДО SteamAuth.Begin и до любой регистрации. Повторный Hello
		// до допуска не виден IsRepeatedHello (пира ещё нет в HostPeerRegistry) — раньше
		// он каждый раз открывал новый OperationStream и инкрементировал PlayerId.
		if (Net.IsHost && !HostRequestThrottle.AllowHello(senderPeerKey,
			NetSession.PeerTcpAddressOf(senderPeerKey), NetSession.PeerSteamIdOf(senderPeerKey)))
		{
			return;
		}
		// MpLog.Version вместо захардкоженного 28: рассинхрон с реальной версией
		// молча отвергал бы каждый in-game Hello
		if (Net.IsHost && IsRepeatedHello(msg, senderPeerKey, applyRateLimit: true))
		{
			return;
		}
		if (Net.IsHost && msg.ProtocolVersion == MpLog.Version && msg.BuildId == MpLog.BuildId)
		{
			if (!string.IsNullOrEmpty(msg.ReleaseWatermark))
			{
				// шаг 4 защиты: кто с какой копии зашёл — на случай, если копию кто-то передал дальше
				MpLog.Info($"HELLO watermark='{msg.ReleaseWatermark}' peer={senderPeerKey} player='{msg.PlayerName ?? "?"}'");
			}
			int peerKey = senderPeerKey;
			ulong steamId = NetSession.PeerSteamIdOf(senderPeerKey);
			bool hasSteamId = steamId != 0;
			if (hasSteamId)
			{
				msg.SteamId = steamId;
				msg.SteamAuthTicket = null;
			}
			SteamAuth.Verdict verdict = SteamAuth.Begin(peerKey, msg, hasSteamId);
			ContinueHostHelloAfterAuth(verdict, msg, senderPeerKey);
			return;
		}
		_saveSync?.HandleMessage(msg, senderPeerKey);
	}

	/// <summary>Продолжение host-Hello после ответа SteamAuth.Begin. Pending (билет ещё
	/// проверяется) НЕ регистрирует пира и не трогает Recovering-слоты: после успешной
	/// валидации тикета SteamAuth сам вызовет _saveSync.OnSteamAuthenticated →
	/// OnClientJoined → AdmitHostPeer. Proceed (Steam недоступен/транспорт подтверждён)
	/// идёт в SaveSync.HandleMessage → OnClientJoined, где допуск и регистрация.</summary>
	internal void ContinueHostHelloAfterAuth(SteamAuth.Verdict verdict, NetMessage msg, int senderPeerKey)
	{
		if (verdict == SteamAuth.Verdict.Failed)
		{
			MpLog.Error($"In-game Hello with failed Steam auth from peer {senderPeerKey}, disconnecting");
			NetSession.DisconnectPeer(senderPeerKey, "steam_auth_failed");
			return;
		}
		if (verdict != SteamAuth.Verdict.Proceed)
		{
			return;
		}
		_saveSync?.HandleMessage(msg, senderPeerKey);
	}

	// MsgType.SaveOffer / SaveRequest / SaveChunk / NoSaveAvailable / SaveMatched / TransferStart / TransferAbort / HostSaveResult /
	// HostSaveFileOffer
	private void HandleCase_SaveTransfer(NetMessage msg, int senderPeerKey)
	{
		// VT205-23: SaveRequest — тяжёлый запрос (хост на фоне читает, хеширует и
		// сжимает сейв). Без окна повторные запросы/abort/Hello заставляли его делать
		// это снова и снова. Честный клиент шлёт один запрос на SaveOffer.
		if (Net != null && Net.IsHost && msg.Type == MsgType.SaveRequest
			&& !HostRequestThrottle.Allow(senderPeerKey, HostRequestThrottle.SaveRequest, 30f))
		{
			return;
		}
		_saveSync?.HandleMessage(msg, senderPeerKey);
	}

	// MsgType.OperationResult
	private void HandleCase_OperationResult(NetMessage msg, int senderPeerKey)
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
	private void HandleCase_TimeSync(NetMessage msg, int senderPeerKey)
	{
		LostHostPause.UnfreezeAfterHostReturn(_instance?._reconnect);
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
	private void HandleCase_OperationSummary(NetMessage msg, int senderPeerKey)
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
	private void HandleCase_VersionSync(NetMessage msg, int senderPeerKey)
	{
		ApplyVersionSnapshots(msg);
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
	private void HandleCase_Tainted(NetMessage msg, int senderPeerKey)
	{
		string notice = msg.Reason == MpTaint.TaintKickMarker
			? MpStrings.Get("mp_taint_kick")
			: (string.IsNullOrEmpty(msg.Reason) ? MpStrings.Get("mp_host_restoring") : msg.Reason);
		try
		{
			Net?.Stop();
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
	private void HandleCase_SessionClosing(NetMessage msg, int senderPeerKey)
	{
		_sessionClosedByHost = true;
		HandleHostDisconnected("mp_host_closed_session");
	}

	// MsgType.PlayerLeaving
	private void HandleCase_PlayerLeaving(NetMessage msg, int senderPeerKey)
	{
		if (Net.IsHost)
		{
			if (!HostRequestThrottle.Allow(senderPeerKey, HostRequestThrottle.PlayerLeaving, 1f))
			{
				return;
			}
			var peer = HostPeerRegistry.Find(senderPeerKey);
			string recoveryKey = peer?.RecoveryKey ?? "";
			bool lateRecovery = !string.IsNullOrEmpty(recoveryKey)
				&& _instance != null && _instance._disconnectPause.IsWaitingFor(recoveryKey);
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
					RelayToOthers(msg, senderPeerKey);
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
				if (lateRecovery && _instance != null)
				{
					_instance.ResolveLateIntentionalLeave(senderPeerKey, recoveryKey, leavingName);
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
	private void HandleCase_Ping(NetMessage msg, int senderPeerKey)
	{
		if (Net.IsHost)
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
			Net.SendToHost(MpJson.Serialize(msg));
		}
		else
		{
			PingSync.HandlePongOnClient(msg);
		}
	}

	// MsgType.PlayersSync
	private void HandleCase_PlayersSync(NetMessage msg, int senderPeerKey)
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
	private void HandleCase_PartyRules(NetMessage msg, int senderPeerKey)
	{
		MpMeta.ApplyOnClient(msg);
	}

	// MsgType.SaveRequestFromClient
	private void HandleCase_SaveRequestFromClient(NetMessage msg, int senderPeerKey)
	{
		if (Net.IsHost)
		{
			SaveRequests.HandleClientSaveRequest(msg, senderPeerKey);
		}
	}

	// MsgType.DependencyQuery
	private void HandleCase_DependencyQuery(NetMessage msg, int senderPeerKey)
	{
		if (Net.IsHost)
		{
			HostDependencyAnswers.Answer(msg, senderPeerKey);
		}
	}

	// MsgType.DependencyStatus
	private void HandleCase_DependencyStatus(NetMessage msg, int senderPeerKey)
	{
		DependencyWaits.HandleStatus(msg);
	}

	// MsgType.OutcomeQuery
	private void HandleCase_OutcomeQuery(NetMessage msg, int senderPeerKey)
	{
		if (Net.IsHost)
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
	private void HandleCase_ClientReady(NetMessage msg, int senderPeerKey)
	{
		if (Net.IsHost)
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
	private void HandleCase_CompanyAssignment(NetMessage msg, int senderPeerKey)
	{
		CompanyClient.ApplyAssignment(msg);
	}

	// MsgType.ActionDenied
	private void HandleCase_ActionDenied(NetMessage msg, int senderPeerKey)
	{
		// квитанция отказа для некомандных типов: сам отказ уже применён хостом,
		// здесь только объяснение игроку (для командных типов причину несёт ack).
		// Троттлинг 3с: drag-размещение даёт пачку отказов на сегмент
		if (Time.unscaledTime >= _nextActionDeniedToastAt)
		{
			_nextActionDeniedToastAt = Time.unscaledTime + 3f;
			NotifyStatic(MpStrings.Get("mp_action_denied_reason", MpStrings.Reason(msg.Reason)));
		}
	}

	// MsgType.PermissionSync
	private void HandleCase_PermissionSync(NetMessage msg, int senderPeerKey)
	{
		Permissions.Apply(msg);
		MpLog.Info(
			$"Permissions updated: buildings={msg.PermBuildings}, tracks={msg.PermTracks}, "
				+ $"demolish={msg.PermDemolish}, vehicles={msg.PermVehicles}");
	}
}
