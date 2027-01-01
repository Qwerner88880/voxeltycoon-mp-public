using System;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Вход в партию: отказ по версии и допуску, Hello, проверка Steam, передача сейва.
internal static class AdmissionMessages
{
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
	internal static void HandleCase_VersionMismatch(NetMessage msg, int senderPeerKey)
	{
		// только от хоста (ToClient в таблице): иначе любой клиент одним сообщением
		// делал хосту Net.Stop() — сессия закрывалась для всех
		ShowVersionRefusal(msg);
		try
		{
			ModEntry.Net.Stop();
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
	internal static void HandleCase_AdmissionDenied(NetMessage msg, int senderPeerKey)
	{
		// только от хоста (см. VersionMismatch)
		MultiplayerState.StatusText = MpStrings.Reason(msg.Reason);
		MpLog.Error($"Host rejected admission: {msg.Reason}");
		try
		{
			ModEntry.Net.Stop();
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
				ModEntry.ForgetOperationStream(recoveringPeerKey);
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
			HostDeferredCommands.CancelLeftBehind();
			PlayerRegistry.HostAddPeer(peerKey, playerId, msg.PlayerName, null, resolvedIdentityGuid);
			OperationOutcomes.SendSummary(peerKey);
			try
			{
				var cursorSync = ModEntry.Cursors;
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
	internal static void HandleCase_Hello(NetMessage msg, int senderPeerKey)
	{
		if (ModEntry.Net.IsHost && !SanitizeHelloFields(msg, senderPeerKey))
		{
			return;
		}
		// VT205-02: throttle ДО SteamAuth.Begin и до любой регистрации. Повторный Hello
		// до допуска не виден IsRepeatedHello (пира ещё нет в HostPeerRegistry) — раньше
		// он каждый раз открывал новый OperationStream и инкрементировал PlayerId.
		if (ModEntry.Net.IsHost && !HostRequestThrottle.AllowHello(senderPeerKey,
			NetSession.PeerTcpAddressOf(senderPeerKey), NetSession.PeerSteamIdOf(senderPeerKey)))
		{
			return;
		}
		// MpLog.Version вместо захардкоженного 28: рассинхрон с реальной версией
		// молча отвергал бы каждый in-game Hello
		if (ModEntry.Net.IsHost && IsRepeatedHello(msg, senderPeerKey, applyRateLimit: true))
		{
			return;
		}
		if (ModEntry.Net.IsHost && msg.ProtocolVersion == MpLog.Version && msg.BuildId == MpLog.BuildId)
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
		ModEntry.HostSaveSync?.HandleMessage(msg, senderPeerKey);
	}

	/// <summary>Продолжение host-Hello после ответа SteamAuth.Begin. Pending (билет ещё
	/// проверяется) НЕ регистрирует пира и не трогает Recovering-слоты: после успешной
	/// валидации тикета SteamAuth сам вызовет _saveSync.OnSteamAuthenticated →
	/// OnClientJoined → AdmitHostPeer. Proceed (Steam недоступен/транспорт подтверждён)
	/// идёт в SaveSync.HandleMessage → OnClientJoined, где допуск и регистрация.</summary>
	internal static void ContinueHostHelloAfterAuth(SteamAuth.Verdict verdict, NetMessage msg, int senderPeerKey)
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
		ModEntry.HostSaveSync?.HandleMessage(msg, senderPeerKey);
	}

	// MsgType.SaveOffer / SaveRequest / SaveChunk / NoSaveAvailable / SaveMatched / TransferStart / TransferAbort / HostSaveResult /
	// HostSaveFileOffer
	internal static void HandleCase_SaveTransfer(NetMessage msg, int senderPeerKey)
	{
		// VT205-23: SaveRequest — тяжёлый запрос (хост на фоне читает, хеширует и
		// сжимает сейв). Без окна повторные запросы/abort/Hello заставляли его делать
		// это снова и снова. Честный клиент шлёт один запрос на SaveOffer.
		if (ModEntry.Net != null && ModEntry.Net.IsHost && msg.Type == MsgType.SaveRequest
			&& !HostRequestThrottle.Allow(senderPeerKey, HostRequestThrottle.SaveRequest, 30f))
		{
			return;
		}
		ModEntry.HostSaveSync?.HandleMessage(msg, senderPeerKey);
	}
}
