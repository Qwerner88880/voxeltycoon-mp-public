using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using VoxelTycoon;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Net;

// Pump-поток и диспетчер: парковка игровых сообщений на время передачи, HandleMessage, admission/join, оффер сейва.
public partial class SaveSync
{
	private readonly List<string> _parked = new();

	// переполнение парковки уже логировано — один раз за эпизод; сбрасывается
	// вместе с очисткой _parked (FlushParked / HandInboxToMainThread)
	private bool _loggedParkOverflow;

	private void FlushParked()
	{
		try
		{
			for (int i = 0; i < _parked.Count; i++)
			{
				NetSession.EnqueueInboxAccounted(_parked[i]);
			}
			if (_parked.Count > 0)
			{
				MpLog.Info($"PUMP: returned {_parked.Count} parked message(s) to Inbox");
			}
			_parked.Clear();
			_loggedParkOverflow = false;
		}
		catch (Exception exNet)
		{
			MpLog.Dbg($"SaveSync.FlushParked failed: {exNet.Message}");
		}
	}

	// Клиент до начала загрузки мира: pump владеет Inbox — сам обрабатывает Hello и сообщения
	// передачи сейва, остальное паркует. Хост и клиент после начала загрузки: Inbox принадлежит
	// главному потоку, парковка отдаётся ему один раз.
	private void PumpLoop(object state)
	{
		// поколение от Start(): AppDomain-статик Running взводится заново при
		// рестарте — по нему старый pump не вышел бы (тот же урок, что у OpJournal)
		int myGeneration = (int)state;
		while (Running && myGeneration == Volatile.Read(ref _pumpGenerationSlot[0]))
		{
			NotePumpBeat();
			if (_net.IsHost || SessionController.Role == SessionRole.Client && SessionController.State >= SessionState.LoadingWorld)
			{
				// передача владения — ОДНОРАЗОВАЯ: только в цикле,
				// где pump ещё владел Inbox. Steady-state дрейн каждые 50мс создавал
				// окно переупорядочения: pump держал старшие сообщения в _parked,
				// ParkedHead был ещё пуст — главный поток брал СВЕЖЕЕ прямо из Inbox
				// и применял его раньше старшего (ровно то, что полосы должны убивать).
				if (_pumpOwnsInbox)
				{
					HandInboxToMainThread();
				}
				// steady state: Inbox принадлежит главному потоку — pump его не трогает
				TickCopyDelivery();
				if (_net.IsHost)
				{
					SendDueJoinStatuses();
				}
				Thread.Sleep(50);
				continue;
			}
			_pumpOwnsInbox = true;
			if (NetSession.TryDequeueInbox(out var raw))
			{
				if (!PumpMessage(raw))
				{
					continue;
				}
			}
			else
			{
				DrainBinaryChunks();
				Thread.Sleep(20);
			}
			DrainBinaryChunks();
		}
		_pumpOwnsInbox = false;
		FlushParked();
	}

	private void HandInboxToMainThread()
	{
		// порядок обязателен: сначала добрать в парковку всё, что накопилось
		// в Inbox, пока pump был занят FinishIncoming (декомпрессия занимает
		// секунды — fresh-сообщения стояли в очереди СТАРШЕ паркованных),
		// и только потом отдать парковку головой
		while (NetSession.TryDequeueInboxKeepBudget(out var stale))
		{
			_parked.Add(stale);
			if (_parked.Count >= 10000)
			{
				// Ровно 10000 — это ещё не потеря: все они уйдут в ParkedHead.
				// Overflow только если после break в Inbox остался хотя бы один кадр.
				if (_net.Inbox.TryPeek(out _))
				{
					NetSession.NoteParkOverflow();
					if (!_loggedParkOverflow)
					{
						_loggedParkOverflow = true;
						MpLog.Error(
							$"PARK-OVERFLOW (handoff >=10000): parking truncated; remaining Inbox stays for main thread; "
							+ $"overflow={NetSession.ParkOverflowCount} handoff={NetSession.ParkHandoffCount}");
					}
				}
				break;
			}
		}
		// СНАЧАЛА заполняем ParkedHead, ПОТОМ публикуем владение: главный поток
		// гейтится только флагом, и в окне «флаг=false, ParkedHead ещё пуст» он
		// применял свежее Inbox-сообщение раньше старших запаркованных —
		// переупорядочение World-полосы, которое этот метод обещал устранить
		if (_parked.Count > 0)
		{
			// парковка отдаётся ГОЛОВОЙ (ParkedHead), не в хвост Inbox —
			// перестановки при передаче владения исчезли
			for (int pi = 0; pi < _parked.Count; pi++)
			{
				NetSession.ParkedHead.Enqueue(_parked[pi]);
			}
			NetSession.NoteParkHandoff(_parked.Count);
			MpLog.Info(
				$"PUMP: {_parked.Count} parked message(s) -> ParkedHead "
				+ $"(overflow={NetSession.ParkOverflowCount} budgetDropped={NetSession.ParkBudgetDropCount} handoff={NetSession.ParkHandoffCount})");
			_parked.Clear();
			_loggedParkOverflow = false;
		}
		_pumpOwnsInbox = false;
	}

	// true = это было Hello или сообщение передачи сейва и оно ушло в HandleMessage;
	// false = сообщение отброшено, запарковано для главного потока либо стало отказом хоста.
	private bool PumpMessage(string raw)
	{
		string original = raw;
		int messageGeneration = NetSession.ParseGenerationAndPeerTag(ref raw, out var peerKey);
		if (messageGeneration >= 0 && messageGeneration != NetSession.CurrentGeneration)
		{
			return false;
		}
		NetMessage message;
		try
		{
			message = MpJson.Deserialize<NetMessage>(raw);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("SaveSync.PumpMessage: MpJson.Deserialize", swallowed);
			return false;
		}
		if (message == null || !Enum.IsDefined(typeof(MsgType), message.Type))
		{
			return false;
		}
		// только от хоста: иначе клиент мог остановить хосту сеть (как в диспетчере)
		if (message.Type == MsgType.VersionMismatch && !_net.IsHost)
		{
			MultiplayerState.StatusText = MpStrings.Get("mp_version_mismatch_client", MpLog.Version, MpLog.BuildId,
				message.ProtocolVersion, message.BuildId ?? "?");
			MpLog.Error(
				$"Host rejected: version/build mismatch (host proto={message.ProtocolVersion} build={message.BuildId ?? "?"}, ours "
					+ $"{MpLog.Version}/{MpLog.BuildId})");
			StopNetQuietly();
			return false;
		}
		if (message.Type == MsgType.AdmissionDenied && !_net.IsHost)
		{
			// раньше не входил в список обрабатываемых здесь типов — уходил в _parked
			// и до игрового обработчика мог не дойти вообще, т.к. хост уже рвёт
			// соединение следом (вход из меню оставался без объяснения причины)
			MultiplayerState.StatusText = MpStrings.Reason(message.Reason);
			MpLog.Error($"Host rejected admission: {message.Reason}");
			try
			{
				ResetIncomingTransfer();
				DrainBinaryChunks();
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"SaveSync.PumpMessage failed: {exNet.Message}");
			}
			StopNetQuietly();
			return false;
		}
		bool isSaveMessage = message.Type is MsgType.SaveOffer
			or MsgType.SaveRequest
			or MsgType.SaveChunk
			or MsgType.NoSaveAvailable
			or MsgType.SaveMatched
			or MsgType.JoinStatus
			or MsgType.TransferStart
			or MsgType.TransferAbort;
		if (message.Type != MsgType.Hello && !isSaveMessage)
		{
			if (_parked.Count < 10000)
			{
				_parked.Add(original);
				if (!NetSession.TryChargeInboxAccounted(original))
				{
					_parked.RemoveAt(_parked.Count - 1);
					NetSession.NoteParkBudgetDrop();
					if (!_loggedParkOverflow)
					{
						_loggedParkOverflow = true;
						MpLog.Info(
							$"PARK-BUDGET: peer {peerKey} message {message.Type} dropped — inbound inbox budget full "
							+ $"(budgetDropped={NetSession.ParkBudgetDropCount})");
					}
				}
			}
			else if (!_loggedParkOverflow)
			{
				// переполнение = потеря игровых кадров (риск рассинхрона) — раньше кадры
				// терялись тихо, без следа в логе. Лог один раз за эпизод: дальше кадры
				// сыплются подряд, построчный лог захламил бы журнал (в отличие от
				// REPLAY-OVERFLOW, эпизод тут не ограничен дисконнектом)
				_loggedParkOverflow = true;
				NetSession.NoteParkOverflow();
				MpLog.Error(
					$"PARK-OVERFLOW (>=10000): game messages are being dropped (first: {message.Type}) — desync risk "
					+ $"overflow={NetSession.ParkOverflowCount} handoff={NetSession.ParkHandoffCount}");
			}
			return false;
		}
		// Хостовых Hello здесь не бывает: pump разбирает кадры только на клиенте до
		// загрузки мира (PumpLoop при IsHost уходит в handoff/sleep). Живой путь
		// хостового Hello — диспетчер ModEntry.HandleCase_Hello (сверка версии,
		// OperationStreams.RegisterPeer) -> HandleMessage -> HandleHello, где версия
		// сверяется ещё раз (диспетчер-путь без предварительной проверки)
		try
		{
			HandleMessage(message, peerKey);
		}
		catch (Exception ex)
		{
			MpLog.Error($"SaveSync.HandleMessage({message.Type}) failed: {ex.Message}");
		}
		return true;
	}

	// Клиенту от хоста — обрыв доставки: приём сброшен, вход не закончится.
	// Вход начинается заново (кнопка, сбой приёма), и обрыв прошлой передачи может
	// войти позже оффера новой: другой номер — приём не сбрасываем
	private void HandleHostTransferAbort(NetMessage msg)
	{
		if (msg.TransferId != 0 && _incomingTransferId != 0 && msg.TransferId != _incomingTransferId)
		{
			MpLog.Info($"TRANSFER-ABORT for transfer {msg.TransferId} — not the incoming one ({_incomingTransferId}), ignored");
			return;
		}
		MpLog.Info($"TRANSFER-ABORT received from host (transfer {msg.TransferId})");
		ResetIncomingTransfer();
		DrainBinaryChunks();
		MultiplayerState.StatusText = MpStrings.Get("mp_sm_send_failed", "host transfer aborted");
		MultiplayerState.Progress = -1;
	}

	private void StopNetQuietly()
	{
		try
		{
			_net.Stop();
		}
		catch (Exception exNet)
		{
			MpLog.Dbg($"SaveSync.StopNetQuietly: _net.Stop failed: {exNet.Message}");
		}
	}

	// Сообщения передачи сейва. Роль получателя проверяется один раз по таблице
	// MessageClassification: хост получает Hello / SaveRequest / TransferAbort (отказ
	// клиента от приёма), клиент — остальное.
	// (HostSaveRequest — LegacyDead: живой путь сохранения по запросу клиента —
	// SaveRequestFromClient, ветвление в диспетчере ModEntry.)
	// Адресная метка запросившему копию только запускает ожидание оффера; обычный тост
	// «хост сохранил» приходит отдельным broadcast-ом и не дублируется.
	private void HandleHostSaveResult(NetMessage msg)
	{
		if (!msg.SaveOk && (msg.Reason == HostDeclinedReason || msg.Reason == HostBusyReason))
		{
			if (msg.SaveFreshCopy)
			{
				if (msg.Reason == HostBusyReason)
				{
					NoteCopyBusy();
				}
				else
				{
					ClearCopyPending();
				}
			}
			StatusMessages.Enqueue(MpStrings.Get(msg.Reason == HostBusyReason ? "mp_save_request_busy" : "mp_save_request_declined"));
			return;
		}
		if (msg.SaveFreshCopy)
		{
			NoteHostSaveResult(msg.SaveOk, true);
			return;
		}
		if (msg.SaveOk)
		{
			StatusMessages.Enqueue(msg.SaveConfirmedFilename != null
				? MpStrings.Get("mp_sm_host_saved_named", msg.SaveConfirmedFilename)
				: MpStrings.Get("mp_sm_host_saved"));
		}
		else
		{
			StatusMessages.Enqueue(MpStrings.Get("mp_sm_host_save_failed"));
		}
	}

	public void HandleMessage(NetMessage msg, int senderKey = 0)
	{
		MpLog.Dbg($"SaveSync.HandleMessage: {msg.Type}, IsHost={_net.IsHost}");
		if (!MessageClassification.AcceptedBy(msg.Type, _net.IsHost))
		{
			MpLog.Dbg($"SaveSync: {msg.Type} пришло не той стороне (IsHost={_net.IsHost}) — отброшено");
			return;
		}
		switch (msg.Type)
		{
			case MsgType.TransferAbort:
				// Both: от хоста — обрыв доставки (клиент сбрасывает приём), от клиента —
				// отказ от приёма (переполнение очереди) — хост останавливает отправку
				if (_net.IsHost)
				{
					NoteClientTransferAbort(senderKey, msg.TransferId);
					break;
				}
				HandleHostTransferAbort(msg);
				break;
			case MsgType.Hello:
				HandleHello(msg, senderKey);
				break;
			case MsgType.SaveOffer:
				HandleOffer(msg);
				break;
			case MsgType.SaveRequest:
				SendFile(msg.SaveFilename, senderKey, msg.WorldSeq, msg.HeldBlocks);
				break;
			case MsgType.TransferStart:
				SteamSnsTransport.ConnectBulk(_net);
				HandleTransferStart(msg);
				break;
			case MsgType.SaveChunk:
				HandleChunkIfCurrent(msg);
				break;
			case MsgType.NoSaveAvailable:
				MultiplayerState.StatusText = MpStrings.Get("mp_ss_host_no_save");
				MultiplayerState.Progress = -1;
				// вход из меню этим закончен; в открытом мире (Reconnecting) попытку повторит ReconnectDriver
				if (SessionController.State == SessionState.Connecting)
				{
					StopNetQuietly();
				}
				break;
			case MsgType.HostSaveResult:
				HandleHostSaveResult(msg);
				break;
			case MsgType.SaveMatched:
				HandleSaveMatched(msg);
				break;
			case MsgType.JoinStatus:
				HandleJoinStatus(msg);
				break;
			case MsgType.HostSaveFileOffer:
				if (!msg.SaveIsExport)
				{
					MpLog.Error("HostSaveFileOffer without export flag — ignoring (protocol violation)");
				}
				else if (_incoming != null || _exportApplyInProgress)
				{
					StatusMessages.Enqueue(MpStrings.Get("mp_export_busy"));
				}
				else
				{
					HandleOffer(msg);
				}
				break;
			// case MsgType.HostSaveRequest удалён как недостижимый: pump не разбирает
			// этот тип (паркуется), в диспетчере ModEntry записи нет, клиент
			// отбрасывает по направлению (ToHost+LegacyDead в MessageClassification);
			// живой путь — SaveRequestFromClient
		}
	}

	// Хост: Hello нового игрока — сверка версии, Steam-аутентификация, затем допуск и вход.
	private void HandleHello(NetMessage msg, int senderKey)
	{
		// pump-поток: без лимита по времени (Unity API), только дубль по nonce
		if (ModEntry.IsRepeatedHello(msg, senderKey, applyRateLimit: false))
		{
			return;
		}
		if (msg.ProtocolVersion != MpLog.Version || msg.BuildId != MpLog.BuildId)
		{
			StatusMessages.Enqueue(MpStrings.Get("mp_version_mismatch_host", msg.ProtocolVersion, MpLog.Version,
				$"{MpLog.ModVersion} {msg.BuildId ?? "?"}/{MpLog.BuildId}"));
			MpLog.Error(
				$"Hello with mismatched version/build: proto {msg.ProtocolVersion}/{MpLog.Version} build "
					+ $"{msg.BuildId ?? "?"}/{MpLog.BuildId}, disconnecting");
			NetSession.SendVersionMismatchAndDisconnect(senderKey, msg);
			return;
		}
		int peerKey = senderKey;
		ulong steamId = NetSession.PeerSteamIdOf(senderKey);
		bool hasSteamId = steamId != 0;
		if (hasSteamId)
		{
			msg.SteamId = steamId;
			msg.SteamAuthTicket = null;
		}
		switch (SteamAuth.Begin(peerKey, msg, hasSteamId))
		{
			case SteamAuth.Verdict.Failed:
				StatusMessages.Enqueue(MpStrings.Get("mp_steam_auth_failed_host"));
				MpLog.Error($"Hello with failed Steam auth from peer {peerKey}, disconnecting");
				NetSession.DisconnectPeer(peerKey, "steam_auth_failed");
				break;
			case SteamAuth.Verdict.Pending:
				break;
			default:
				OnClientJoined(msg.PlayerName, senderKey, msg);
				break;
		}
	}
	// Клиент: чанк принимается только для текущей, не отменённой попытки входа.
	private void HandleChunkIfCurrent(NetMessage msg)
	{
		if (MultiplayerState.JoinCancelled)
		{
			if (!_loggedDropCancelled)
			{
				_loggedDropCancelled = true;
				MpLog.Info($"SaveChunk dropped: JoinCancelled (index {msg.ChunkIndex})");
			}
			ResetIncomingTransfer();
		}
		else if (IsStaleTransfer())
		{
			if (!_loggedDropStale)
			{
				_loggedDropStale = true;
				MpLog.Info(
					$"SaveChunk dropped: stale (incoming={_incomingAttemptId ?? "<null>"} "
						+ $"current={MultiplayerState.JoinAttemptId ?? "<null>"}, index {msg.ChunkIndex})");
				MultiplayerState.StatusText = MpStrings.Get("mp_ss_attempt_mismatch");
			}
		}
		else
		{
			HandleChunk(msg);
		}
	}

	private void AssignCompanyOnJoin(NetMessage hello, int peerKey)
	{
		if (!_net.IsHost || peerKey == 0)
		{
			return;
		}
		string identityGuid = SteamIdentityRegistry.ResolvedIdentityGuid(hello, peerKey);
		if (string.IsNullOrEmpty(identityGuid))
		{
			MpLog.Info("COMPANY join without identity guid — coop fallback (main company)");
			identityGuid = null;
		}
		string capturedGuid = identityGuid;
		string capturedName = hello.PlayerName;
		MultiplayerState.RunOnMainThread(() =>
		{
			try
			{
				bool created = false;
				CompanyRecord record;
				if (capturedGuid != null)
				{
					record = CompanyRegistry.AssignOrProvision(capturedGuid, capturedName, out created);
				}
				else
				{
					CompanyRegistry.EnsureMain();
					record = CompanyRegistry.MainRecord;
				}
				if (record == null)
				{
					MpLog.Error("COMPANY assignment failed: no main company (managers not ready?)");
				}
				else
				{
					CompanySync.AnnounceProvisioned(created);
					var peer = HostPeerRegistry.Find(peerKey);
					if (peer != null)
					{
						peer.CompanyGuid = record.Guid;
					}
					if (NetSession.HasPeer(peerKey))
					{
						string companySnapshotJson = FilterAssignmentSnapshot(capturedGuid);
						NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
						{
							Type = MsgType.CompanyAssignment,
							PlayerIdentityGuid = capturedGuid,
							AssignedCompanyGuid = record.Guid,
							CompaniesJson = companySnapshotJson
						}));
						MpLog.Info(
							$"COMPANY assigned peer {peerKey} -> '{record.Name}' "
								+ $"(id={record.CompanyId}{(created ? ", PROVISIONED" : ", existing")}, mode={CompanyRegistry.Mode})");
					}
				}
			}
			catch (Exception assignmentError)
			{
				MpLog.Error($"AssignCompanyOnJoin failed: {assignmentError.Message}");
			}
		});
	}

	// VT205-01: в CompanyAssignment уходит только собственная привязка получателя;
	// пустой GUID или ошибка фильтра — fail-closed снимок без привязок.
	private static string FilterAssignmentSnapshot(string capturedGuid)
	{
		try
		{
			var snapshot = MpJson.Deserialize<CompanyRegistry.Snapshot>(CompanyRegistry.SerializeSnapshot());
			if (snapshot == null)
			{
				return CompanyRegistry.SerializeCompanies();
			}
			snapshot.Bindings ??= new List<PlayerBinding>();
			if (!string.IsNullOrEmpty(capturedGuid))
			{
				snapshot.Bindings.RemoveAll(
					pb => !string.Equals(pb.PlayerGuid, capturedGuid, StringComparison.Ordinal));
			}
			else
			{
				snapshot.Bindings.Clear();
			}
			return MpJson.Serialize(snapshot);
		}
		catch (Exception ex)
		{
			MpLog.Error($"Assignment snapshot filter failed: {ex.Message}");
			return CompanyRegistry.SerializeCompanies();
		}
	}

	/// <summary>Лимит игроков и «по одному»: вход сопровождается сейвом мира в общий файл и границей операций
	/// (_lastOfferWorldSeq, _offerManifest), общими на всех. Если второй гость заходил, пока первому ещё шёл мир,
	/// сейв и граница перезаписывались — первый мог получить чужой файл/границу и разойтись с хостом.
	/// Поэтому, пока кто-то ещё грузится, следующий ждёт очереди у двери.</summary>
	private static Capacity CapacityOf(int senderKey, string playerName, NetMessage hello)
	{
		ulong joinerSteamId = SteamIdentityRegistry.SteamIdOf(senderKey);
		string joinerGuid = hello?.PlayerIdentityGuid;
		int others = 0;
		foreach (int peerKey in HostPeerRegistry.AllPeerKeys())
		{
			if (peerKey == senderKey)
			{
				continue;
			}
			var other = HostPeerRegistry.Find(peerKey);
			// своё же место, сохранённое для переподключения, — не «чужой» игрок: иначе в полном мире упавший
			// гость не мог вернуться 120 с («мир заполнен»)
			if (other != null && other.RecoveringUntil > 0 && IsSameIdentity(peerKey, joinerSteamId, joinerGuid))
			{
				continue;
			}
			others++;
		}
		// +1 — сам хост
		if (others + 1 >= MpSettings.MaxPlayers)
		{
			MpLog.Info($"JOIN-DENIED: peer {senderKey} ('{playerName ?? "?"}') — мир полон ({others + 1}/{MpSettings.MaxPlayers})");
			return Capacity.Full;
		}
		foreach (int loadingKey in HostPeerRegistry.LoadingPeerKeys())
		{
			var loading = HostPeerRegistry.Find(loadingKey);
			// отключившийся (ждёт переподключения) очередь не держит. Предел по времени — тот же, что терпение
			// liveness к грузящемуся гостю (15 мин): было 3 мин, меньше нормального входа (~5 мин на большом мире),
			// и медленный, но живой вход переставал защищать свои сейв и границу
			// пока мир этому гостю реально передаётся — держим всегда, сколько бы это ни длилось
			bool blocking = loading != null
				&& loading.RecoveringUntil == 0
				&& (IsSendingTo(loadingKey) || (System.DateTime.UtcNow - loading.OpenedAtUtc).TotalMinutes < 15.0);
			if (loadingKey == senderKey || !blocking)
			{
				continue;
			}
			// тот же игрок вернулся новым соединением, а обрыв старого хост ещё не заметил: ждать
			// самого себя незачем — старое соединение закрывается
			if (IsSameVerifiedPlayer(loadingKey, senderKey, joinerGuid))
			{
				MpLog.Info($"JOIN-REPLACE: peer {senderKey} ('{playerName ?? "?"}') вернулся, прежнее соединение {loadingKey} закрывается");
				NetSession.DisconnectPeer(loadingKey, "replaced by a new connection of the same player");
				continue;
			}
			return Capacity.Busy;
		}
		return Capacity.Free;
	}

	private enum Capacity
	{
		Free,
		Full,
		Busy
	}

	// Закрыть чужое соединение по одной заявке из Hello нельзя: совпасть должна личность Steam, а у
	// игроков без Steam — заявленная личность вместе с адресом
	private static bool IsSameVerifiedPlayer(int oldPeerKey, int newPeerKey, string identityGuid)
	{
		ulong oldSteamId = SteamIdentityRegistry.SteamIdOf(oldPeerKey);
		ulong newSteamId = SteamIdentityRegistry.SteamIdOf(newPeerKey);
		if (oldSteamId != 0 || newSteamId != 0)
		{
			return oldSteamId == newSteamId;
		}
		string address = NetSession.PeerTcpAddressOf(newPeerKey);
		return !string.IsNullOrEmpty(address)
			&& string.Equals(address, NetSession.PeerTcpAddressOf(oldPeerKey), StringComparison.Ordinal)
			&& !string.IsNullOrEmpty(identityGuid)
			&& string.Equals(PlayerRegistry.IdentityGuidOfPeer(oldPeerKey), identityGuid, StringComparison.Ordinal);
	}

	private static bool IsSameIdentity(int peerKey, ulong steamId, string identityGuid)
	{
		ulong otherSteamId = SteamIdentityRegistry.SteamIdOf(peerKey);
		if (steamId != 0 && otherSteamId != 0)
		{
			return steamId == otherSteamId;
		}
		string otherGuid = PlayerRegistry.IdentityGuidOfPeer(peerKey);
		return !string.IsNullOrEmpty(identityGuid) && string.Equals(otherGuid, identityGuid, StringComparison.Ordinal);
	}

	internal void OnSteamAuthenticated(int peerKey, NetMessage hello)
	{
		try
		{
			OnClientJoined(hello.PlayerName, peerKey, hello);
		}
		catch (Exception ex)
		{
			MpLog.Error($"OnSteamAuthenticated failed: {ex.Message}");
		}
	}

	// «Нет сейва» — отказ КОНКРЕТНОМУ входящему. Раньше три отказа в OnClientJoined
	// уходили broadcast'ом: каждый готовый клиент применял к себе чужой статус входа
	// (mp_ss_host_no_save + Progress=-1) — состояние портилось до конца сессии,
	// хотя этот игрок ничего не просил. peerKey=0 (тег кадра не разобран) — адреса
	// нет, оставляем broadcast, чтобы гость всё же узнал отказ.
	private void SendNoSaveAvailable(int peerKey)
	{
		_door.Forget(peerKey);
		string json = MpJson.Serialize(new NetMessage
		{
			Type = MsgType.NoSaveAvailable
		});
		if (peerKey != 0)
		{
			NetSession.SendToPeerKey(peerKey, json);
		}
		else
		{
			_net.Broadcast(json);
		}
	}

	private void OnClientJoined(string playerName, int senderKey = 0, NetMessage hello = null)
	{
		// anti-tamper по сети: клиент с файлом, отличным от хостового (вырезанная проверка, правка IL),
		// не допускается — до выдачи сейва и назначения компании
		if (hello != null && !VoxelTycoonMP.AntiTamper.AcceptClientHash(hello.AssemblyHash))
		{
			MpLog.Info($"ANTI-TAMPER: peer {senderKey} ('{playerName ?? "?"}') хэш файла не совпал с хостовым");
			NetSession.SendAdmissionDeniedAndDisconnect(senderKey, "client_tampered");
			return;
		}
		// единая точка допуска: раньше её не было ни на одном из путей входа
		// (меню/прямой вход/реконнект — все сюда сходятся), проверяем ДО выдачи сейва
		// и назначения компании, а не после
		if (!SessionWhitelist.CheckAdmission(senderKey, out var whitelistReason))
		{
			ulong deniedSteamId = SteamIdentityRegistry.SteamIdOf(senderKey);
			if (whitelistReason != "whitelist_denied" || deniedSteamId == 0 || _door.RecentlyDeclined(deniedSteamId))
			{
				string refusal = whitelistReason == "whitelist_denied" && deniedSteamId != 0 ? "host_declined" : whitelistReason;
				MpLog.Info($"WHITELIST-DENIED: peer {senderKey} ('{playerName ?? "?"}'): {refusal}");
				_door.Forget(senderKey);
				NetSession.SendAdmissionDeniedAndDisconnect(senderKey, refusal);
				return;
			}
			// незнакомый игрок ждёт у двери, а хост видит запрос «разрешить?»: после «Разрешить»
			// гость входит сам. Отказ с просьбой зайти ещё раз сбивал с толку — в первых логах
			// живых игроков так закончились 12 входов из 41
			if (HoldAtDoor(senderKey, playerName, hello, JoinPhase.WaitingHost, whitelistReason))
			{
				string requesterName = playerName;
				string requesterWatermark = hello?.ReleaseWatermark;
				MultiplayerState.RunOnMainThread(() => ModEntry.ShowJoinRequest(deniedSteamId, requesterName, requesterWatermark));
			}
			return;
		}
		switch (CapacityOf(senderKey, playerName, hello))
		{
			case Capacity.Full:
				_door.Forget(senderKey);
				NetSession.SendAdmissionDeniedAndDisconnect(senderKey, "lobby_full");
				return;
			case Capacity.Busy:
				HoldAtDoor(senderKey, playerName, hello, JoinPhase.Queue, "host_busy_joining");
				return;
		}
		// это конкретное соединение прошло допуск — быстрые пути (SendFile reconnect-инстант)
		// сверяются с этой отметкой, а не гоняют CheckAdmission заново на каждое сообщение
		SessionWhitelist.MarkAdmitted(senderKey);
		// VT205-02: поток операций, PlayerId, ростер и dedup Recovering-слота создаются
		// ТОЛЬКО здесь — после Steam-auth, whitelist и capacity. Раньше это делал
		// HandleCase_Hello ещё до проверки тикета/whitelist (pre-auth DoS и снятие
		// чужого Recovering-слота заявленным GUID).
		if (!ModEntry.AdmitHostPeer(senderKey, hello))
		{
			_door.Forget(senderKey);
			return;
		}
		NotePreparing(senderKey, playerName, hello);
		_joiningPeerKey = senderKey;
		MultiplayerState.JoiningPeerKey = senderKey;
		// реальный nonce из Hello: по нему BeginApply(msg) восстанавливает контекст актора
		// при повторном применении отложенной операции (пустая строка оставляла FindByNonce
		// мёртвым — весь фикс BeginApply(NetMessage) не работал)
		HostPeerRegistry.Open(senderKey, playerName, hello?.JoinNonce);
		AssignCompanyOnJoin(hello, senderKey);
		MpLog.Info($"Client joining: {playerName}");
		ModEntry.OnClientJoinStarted();
		MultiplayerState.JoinReplay = true;
		MpLog.Info($"JoinReplay: window opened (client '{playerName}' loading)");
		string displayName = string.IsNullOrEmpty(playerName) ? MpStrings.Get("mp_preview_player") : playerName;
		StatusMessages.Enqueue(MpStrings.Get("mp_sm_player_joined", displayName));
		MpLog.Dbg($"OnClientJoined({displayName}): queuing main-thread work.");
		MultiplayerState.RunOnMainThread(() =>
		{
			MpLog.Dbg($"OnClientJoined main-thread callback running. Company.Current={(Company.Current != null ? "non-null" : "null")}");
			ExtendedSaveMetadata metadata;
			if (Company.Current != null)
			{
				try
				{
					// рельеф, правленный хостом, уходит клиентам до снимка: в одном кадре
					// не должны смешаться записи, уже попавшие в снимок, и правки после него
					TerrainSync.FlushBeforeSnapshot();
					metadata = MpWorldSave.Save("Multiplayer");
					_offerManifest = ModCompatibility.BuildManifest();
					_offerWorldCheck = WorldCheck.Capture()?.Serialize();
					// слот хоста остаётся полным; клиенту уходит отдельная санитизированная
					// копия без сырых PlayerIdentityGuid (VT205-01). Не смогли её сделать —
					// честно отказываем, а не отдаём полный слот хоста как раньше.
					if (string.IsNullOrEmpty(TransferCopies.Create(metadata)))
					{
						MpLog.Error("JoinReplay: guest-facing transfer snapshot failed — refusing to offer the raw host slot");
						StatusMessages.Enqueue(MpStrings.Get("mp_sm_snapshot_failed", "transfer snapshot"));
						SendNoSaveAvailable(senderKey);
						return;
					}
					string probeJson = TerrainTrim.TakeProbeJson();
					if (probeJson != null && senderKey != 0)
					{
						NetSession.SendToPeerKey(senderKey, probeJson);
					}
					// seq оффера — В МОМЕНТ сейва на главном потоке (раньше
					// читался позже в потоке оффера и «завышался» операциями между
					// сейвом и оффером; кэш клиента помечался завышенным seq)
					_lastOfferWorldSeq = OperationStreams.WorldSeq;
					OpJournal.StartWorld((metadata?.Filename) ?? "mp");
					OpJournal.TruncateTo(OperationStreams.WorldSeq);
					MpLog.Dbg($"Autosave() returned filename={metadata?.Filename}, name={metadata?.Name}");
				}
				catch (Exception ex)
				{
					MpLog.Error($"Autosave() threw: {ex}");
					StatusMessages.Enqueue(MpStrings.Get("mp_sm_snapshot_failed", ex.Message));
					// не оставляем гостя в loading: раньше он висел до собственного 20-секундного
					// watchdog'а, а запись пира держала окно host_busy_joining и перезапускалась
					// каждым ретраем. NoSaveAvailable — штатный путь отказа: гость сразу
					// фейлит вход и дисконнектится, хост убирает запись пира
					SendNoSaveAvailable(senderKey);
					return;
				}
			}
			else
			{
				string selected = MultiplayerState.SelectedSaveFilename;
				metadata = !string.IsNullOrEmpty(selected)
					? SaveManager.GetAllMetadata<ExtendedSaveMetadata>().FirstOrDefault(x => x.Filename == selected)
					: FindContinueSave();
				if (metadata == null)
				{
					SendNoSaveAvailable(senderKey);
					return;
				}
			}
			// MpWorldSave.Save может вернуть null и без исключения: тот же честный отказ —
			// раньше NRE на metadata.Filename ниже проглатывался PumpMainThreadActions,
			// и гость тихо зависал
			if (metadata == null)
			{
				MpLog.Error("JoinReplay: snapshot metadata is null — telling client no save available");
				SendNoSaveAvailable(senderKey);
				return;
			}
			MpLog.Dbg($"Chose metadata: filename={metadata.Filename}, name={metadata.Name}. Spawning offer thread.");
			var captured = metadata;
			int capturedPeerKey = senderKey;
			var offerThread = new Thread(() =>
			{
				OfferSave(captured, capturedPeerKey, hello?.HasWorldPieces == true);
			})
			{
				IsBackground = true,
				Name = "VTMP-Offer"
			};
			offerThread.Start();
		});
	}

	// манифест модов мира на момент сейва (собирается на главном потоке)
	private string[] _offerManifest;

	// образцы земли и число построек на тот же момент
	private string _offerWorldCheck;

	private void OfferSave(ExtendedSaveMetadata metadata, int forPeerKey = 0, bool guestHasPieces = false)
	{
		// VT205-01: отдаём ТОЛЬКО санитизированную копию. Фолбэк на сам слот хоста
		// (сырые PlayerIdentityGuid) убран: нет копии — честный отказ.
		string savePath = TransferCopies.PathFor(metadata.Filename);
		if (savePath == null)
		{
			MpLog.Error($"OfferSave: no guest-facing transfer snapshot for '{metadata.Filename}' — refusing to offer the raw host slot");
			SendNoSaveAvailable(forPeerKey != 0 ? forPeerKey : _joiningPeerKey);
			return;
		}
		MpLog.Info($"SaveSync: offering '{metadata.Filename}' ({metadata.Name})");
		MpLog.Dbg($"OfferSave: path={savePath}, exists={File.Exists(savePath)}");
		if (!File.Exists(savePath))
		{
			MpLog.Error("OfferSave: file does not exist, aborting offer.");
			// честный отказ, как в OnClientJoined: молчаливый выход оставлял гостя
			// висеть до собственного watchdog-таймаута
			SendNoSaveAvailable(forPeerKey != 0 ? forPeerKey : _joiningPeerKey);
			return;
		}
		long compressedSize = 0;
		long saveSize;
		string saveHash;
		string worldIndex = null;
		try
		{
			byte[] saveBytes = File.ReadAllBytes(savePath);
			saveSize = saveBytes.LongLength;
			saveHash = ComputeHash(saveBytes);
			compressedSize = GetOrBuildCheckpoint(savePath, saveBytes, saveHash).Packed.LongLength;
			if (guestHasPieces)
			{
				worldIndex = BuildWorldIndex(saveBytes, saveHash);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"OfferSave: failed to read/hash file: {ex}");
			StatusMessages.Enqueue(MpStrings.Get("mp_sm_read_failed", ex.Message));
			// тот же честный отказ гостю — иначе он висел до watchdog-таймаута
			SendNoSaveAvailable(forPeerKey != 0 ? forPeerKey : _joiningPeerKey);
			return;
		}
		// Instant-пропуск по ClientSaveHash из Hello удалён вместе с клиентским кэшем
		// (MultiplayerState.ClientCacheEnabled = false): клиент всегда несёт hash = null
		// (GetLocalSaveHash в MainMenuFrame-патче), поэтому каждому входящему — полный оффер.
		// Оставшийся быстрый путь входа без передачи — INSTANT REJOIN по WorldSeq (SendFile)
		// seq снят при сейве (главный поток) — НЕ перезаписываем операциями
		// между сейвом и оффером
		MpLog.Dbg($"OfferSave: sending SaveOffer to joining peer, size={saveSize}, hash={saveHash}, worldSeq={_lastOfferWorldSeq}");
		NoteServable(metadata.Filename);
		string saveOfferJson = MpJson.Serialize(new NetMessage
		{
			Type = MsgType.SaveOffer,
			SaveFilename = metadata.Filename,
			SaveDisplayName = metadata.Name,
			SaveSize = saveSize,
			SaveHash = saveHash,
			SaveCompressed = true,
			CompressedSize = compressedSize,
			WorldSeq = _lastOfferWorldSeq,
			ModManifest = _offerManifest,
			WorldIndex = worldIndex,
			WorldCheck = _offerWorldCheck
		});
		int targetKey = forPeerKey != 0 ? forPeerKey : _joiningPeerKey;
		_door.Forget(targetKey);
		if (targetKey != 0 && _net.SendToPeer(targetKey, saveOfferJson))
		{
			MpLog.Info($"OfferSave: sent to joining peer {forPeerKey} only (B08)");
		}
		else
		{
			MpLog.Error($"OfferSave: targeted send FAILED for peer {forPeerKey} — offer dropped (no broadcast)");
		}
	}
}
