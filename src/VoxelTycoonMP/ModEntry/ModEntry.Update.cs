using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Кадровый насос: порядок тиков кадра и разбор входящих сообщений.
public partial class ModEntry
{
	private readonly CitySync _citySync = new();

	private float _lastTimeSyncHeartbeat;


	private float _lastHostRxAt = -1f;

	private bool _tempNetSaveCleaned;

	private static int _versionSyncCounter;

	// Кадр мода приходил хотя бы раз после загрузки этого мира (см. ModManagerGuard)
	private bool _updatesSeen;

	// секундомер участков кадра для показателей
	private readonly MetricsFrameClock _frameClock = new();

	protected override void OnUpdate()
	{
		_updatesSeen = true;
		_frameClock.Start();
		long usedBefore = MpMetrics.UsedMemory();
		int collectionsBefore = GC.CollectionCount(0);
		try
		{
			RunFrame();
		}
		catch (Exception ex)
		{
			// игра тоже только записала бы его, но в свой Player.log: в присланных логах мода сбой
			// кадра был не виден вовсе
			_frameWatch.NoteFrameError(ex);
		}
		_frameClock.Stop();
		// после сборки мусора разница ничего не говорит о выделенном за кадр
		long allocated = GC.CollectionCount(0) == collectionsBefore ? Math.Max(0L, MpMetrics.UsedMemory() - usedBefore) : 0L;
		MpMetrics.EndFrame(_frameClock, allocated);
	}

	private void RunFrame()
	{
		TickOutsideSession();
		if (LiveTest.Active)
		{
			_liveTest.TickLiveTest();
		}
		if (Net == null || SessionController.Role == SessionRole.Off)
		{
			return;
		}
		if (!Net.IsHost && ClientLinkLost())
		{
			return;
		}
		if (_reconnect.IsActive)
		{
			_reconnect.Update(Net);
		}
		if (Net == null)
		{
			// GiveUpReconnect синхронно завершает сессию (Net=null) —
			// следующая строка кадра обращалась к мёртвому Net (NRE каждый отказ)
			return;
		}
		_frameClock.Mark(FrameSection.Session);
		TickSessionSyncs();
		if (!Net.IsHost)
		{
			_frameClock.Mark(FrameSection.ClientStreams);
			TickClientStreams();
		}
		else
		{
			_frameClock.Mark(FrameSection.HostDuties);
			_healthLog.LogPosHealthHost();
			CheckPeerLiveness();
			RetryDeferredCommands();
			GhostRelay.FlushGhostRelay();
		}
		if (Net == null)
		{
			// CheckPeerLiveness синхронно завершил сессию (хост потерян):
			// дальнейший кадр обращается к Net — выходим
			return;
		}
		_frameClock.Mark(FrameSection.WorldSyncs);
		TickWorldSyncs();
		if (Net == null)
		{
			// TickWorldSyncs — длинная цепочка подсистем: синхронный разрыв сессии
			// внутри неё обращал бы следующие тики к мёртвому Net (NRE на Net.IsHost)
			return;
		}
		_frameClock.Mark(FrameSection.Join);
		TickJoinHousekeeping();
		_frameClock.Mark(FrameSection.Heartbeat);
		TickHostHeartbeat();
		_frameClock.Mark(FrameSection.Inbox);
		float pumpStartedAt = Time.realtimeSinceStartup;
		int inboxMessagesProcessed = PumpInbox();
		_healthLog.LogHostHealth(pumpStartedAt, inboxMessagesProcessed);
	}

	// Работает и без сессии: карта, уборка временного сейва, кнопка тулбара, статусы передачи.
	private void TickOutsideSession()
	{
		_frameWatch.FreezeWatchdog();
		_hostAutosave.SyncHostAutosaveSuppression();
		MultiplayerState.PumpMainThreadActions();
		// сообщение, ждавшее смены сцены (исход чекпоинта перед загрузкой другого мира или
		// новой игры), — тостом, как только в новом мире есть чем показать
		string pendingNotice = MultiplayerState.TakePendingNotice();
		if (pendingNotice != null)
		{
			NotifyStatic(pendingNotice);
		}
		// Контракты живут и без раздачи в мире раздельных предприятий, а оценивались только
		// в ветке хоста: в соло они не истекали и не теряли удовлетворённость, хотя поставки
		// засчитывались. Значки над складами и тосты «подписан/завершён» обновляются тем же
		// тиком, что и на хосте: в одиночной игре TickWorldSyncs не выполняется.
		if (SessionController.Role == SessionRole.Off && CompanyRegistry.IsSeparate)
		{
			TickSoloContracts();
			ContractBadges.Tick();
		}
		// карта: доступность ДО ранних выходов MP-Update — при выключенной
		// сессии контроллер сам сбрасывает мир/UI; sessionActive передаём явно
		MapOverlayController.Tick(Net != null && SessionController.Role != SessionRole.Off);
		if (!_tempNetSaveCleaned)
		{
			_tempNetSaveCleaned = true;
			NetSaveCleanup.CleanupTempNetSave();
		}
		if (!_toolbarButtonAdded)
		{
			TryAddToolbarButton();
		}
		// У мирового экземпляра SaveSync на клиенте pump остановлен (Stop при входе),
		// поэтому таймаут копии тикаем здесь, на главном потоке, каждый кадр.
		_saveSync?.TickCopyDelivery();
		_saveSync?.TickDoor();
		if (_saveSync != null)
		{
			while (_saveSync.StatusMessages.TryDequeue(out string queued))
			{
				MpToasts.Show(queued);
			}
		}
	}

	// Одиночный/офлайн мир separate: контракты продолжают тикать, а тосты по изменению
	// снимка показываются без сети. Вынесено отдельным методом, чтобы этот путь можно было
	// проверить без Unity-цикла; ContractBadges.Tick (зависит от UnityEngine.Time) зовётся
	// рядом в TickOutsideSession.
	internal static void TickSoloContracts()
	{
		ContractRegistry.TickHost();
		ContractSync.NotifyChanges();
	}

	// Клиент: сторож связи с хостом. true = связь потеряна, мир заморожен, запущен реконнект —
	// остаток кадра пропускается.
	private bool ClientLinkLost()
	{
		float hostIdleSeconds = NetSession.PeerIdleSeconds(0);
		// IdleSeconds(нет записи в карте живости) == 0f — «>= 0f» принимало это за свежий
		// сигнал и обновляло метку каждый кадр: сторож 20с недостижим, пока записи нет
		// (случай закрывала только неявная связка NoteGone(0) -> RaiseLinkLost). Строгое
		// «> 0f» пропускает лишь отсутствие записи: без неё метка стареет и сторож звучит
		// сам. Для живой записи 0f возможна разве что кадр-другой (квант float у секунд
		// с момента старта процесса), дальше разность > 0 — порогу 20с это не мешает.
		if (hostIdleSeconds is > 0f and < 20f)
		{
			_lastHostRxAt = Time.unscaledTime;
		}
		if (_lastHostRxAt > 0f
			&& !_reconnect.IsActive
			&& (SessionController.State == SessionState.Ready
				|| SessionController.State == SessionState.ReceivingCheckpoint
				|| SessionController.State == SessionState.LoadingWorld)
			&& Time.unscaledTime - _lastHostRxAt > 20f)
		{
			MpLog.Info("LINK-WATCHDOG: 20с без сообщений хоста — считаем связь потерянной");
			Net.FlagHostDisconnected();
		}
		if (!Net.ConsumeHostDisconnected())
		{
			return false;
		}
		LostHostPause.PauseWorldForLostHost();
		MultiplayerState.ClientFrozen = true;
		NotifyStatic(MpStrings.Get("mp_frozen_blocked"));
		_reconnect.OnLinkLost(_sessionClosedByHost, HandleHostDisconnected);
		return true;
	}

	// Тики, общие для обеих ролей, плюс хостовые рассылки состояния.
	private void TickSessionSyncs()
	{
		if (Net.IsHost)
		{
			_disconnectPause.CheckDisconnectEpisode();
			SteamAuth.Tick();
			StatsSync.TickHost();
			WorldStateSync.TickHost();
			CityGrowthSync.Tick();
			RouteSync.TickRouteDebounce();
			MoneySync.FlushMoneySync();
		}
		// Насос заглушек перестройщика (запасной путь TrackRebuildSync) нужен ОБЕИМ ролям: хост
		// рассылает замены всем, клиент шлёт хосту. Host-only точка насоса оставляла клиентский
		// буфер неотправленным навсегда (при отказе основного патча — рассинхрон заглушек).
		TrackRebuildSync.FlushEventPending();
		SteamSnsTransport.Tick();
		_cursorSync.Update(Net);
		_cursorSync.DrainPackets();
		_frameClock.Mark(FrameSection.Ui);
		_uiTick.TickMultiplayerUi();
		_frameClock.Mark(FrameSection.Session);
		_citySync.Update(Net);
		RouteEditSync.Update(Net);
		LogShareRelay.TickLogShare();
	}

	// Клиент: поток позиций/груза (не больше 64 пакетов за кадр) и очереди отложенного применения.
	private void TickClientStreams()
	{
		try
		{
			int positionMessagesProcessed = 0;
			while (positionMessagesProcessed < 64 && NetSession.PositionInbox.TryDequeue(out string positionJson))
			{
				positionMessagesProcessed++;
				_vehicleSync.Positions.HandlePositionJson(positionJson);
			}
			byte[] positionBytes;
			while (positionMessagesProcessed < 64 && NetSession.PositionBinInbox.TryDequeue(out positionBytes))
			{
				positionMessagesProcessed++;
				_vehicleSync.Positions.HandlePositionBinary(positionBytes);
			}
			while (positionMessagesProcessed < 64 && NetSession.CargoBinInbox.TryDequeue(out positionBytes))
			{
				positionMessagesProcessed++;
				_cargoBridge.HandleCargoBinary(positionBytes);
			}
			_vehicleSync.Positions.UpdateClient(VehicleSync.FindVehiclePublic);
		}
		catch (Exception ex)
		{
			MpLog.Error($"PositionStream client update failed: {ex.Message}");
		}
		CheckPeerLiveness();
		_healthLog.LogPosHealthClient();
		GuestConfirmations.LogHealth(ref _lastDeferredHealthLogAt);
		BuildingResyncRequests.Flush();
		PendingCommands.Scan();
		TickGuestDeferred();
	}

	private void TickWorldSyncs()
	{
		_buildPreview.Tick();
		_terrainSync.Update(Net);
		if (Net.IsHost)
		{
			MoneySync.TickCompanyHooks();
			MoneySync.FlushMoneySync();
			CompanyResearchSync.FlushIfDirty();
			AuthorshipSync.FlushIfDirty();
			ContractRegistry.TickHost();
			ContractSync.FlushIfDirty();
			ModStateSync.TickHost();
			ModFieldSync.TickHost();
			WorldSyncHost.Tick();
			LinkCheckHost.Tick();
			_vehicleSync.UpdateHost(Net);
			_productionSync.UpdateHost(Net);
			_conveyorSync.FlushHost(Net);
			_conveyorSync.UpdateCensus(Net);
		}
		RemovalFlow.ClientTick();
		ContractBadges.Tick();
		WorldSyncClient.Tick();
		ProductionSync.ApplyDeferredStorageEntries();
		WorldSyncClient.TickFleetChunkStall();
		if (Net.IsHost && Net.HasAudience())
		{
			_guestCatchUp.ContinueReplayFlush();
		}
		if (Net != null && Net.IsActive && !Net.IsHost)
		{
			_conveyorSync.UpdateParkedSpawns();
			// бинарные чанки разбирает pump, пока он владеет передачей (джойн):
			// параллельный дрейн двумя потоками гонял _expectedChunkIndex
			if (_saveSync == null || !_saveSync.PumpOwnsInbox)
			{
				_saveSync?.DrainBinaryChunks();
			}
		}
	}

	// Хвосты входа игроков: снятие паузы, когда аудитории не осталось; отключение пиров,
	// переполнивших буфер повтора; истёкшие окна восстановления.
	private void TickJoinHousekeeping()
	{
		if (_joinPause.IsActive && Net.IsHost && !Net.HasAudience())
		{
			// Стираем только хвосты сорвавшегося входа. Recovering-запись — окно
			// реконнекта ДРУГОГО игрока (KeepForRecovery, 120 с): она не должна
			// кончаться из-за того, что входивший в этот момент пир сорвался.
			// Стертая здесь без парной чистки PlayerRegistry, она оставляла
			// игрока-призрака «восстанавливается» до конца сессии — SweepExpiredRecovery
			// чистит ростер только по записям, которые ещё в реестре.
			foreach (int peerKey in HostPeerRegistry.AllPeerKeys())
			{
				if (HostPeerRegistry.Find(peerKey)?.RecoveringUntil > 0)
				{
					continue;
				}
				HostPeerRegistry.Remove(peerKey);
			}
			MultiplayerState.JoinReplay = false;
			_joinPause.ResumeIfPausedForJoin();
		}
		var overflowedPeers = HostPeerRegistry.OverflowedPeers();
		for (int i = 0; i < overflowedPeers.Count; i++)
		{
			MpLog.Error($"REPLAY-OVERFLOW: disconnecting peer {overflowedPeers[i]} for fresh baseline");
			NetSession.DisconnectPeer(overflowedPeers[i], "replay overflow");
			JoinPause.CloseJoinAttempt(overflowedPeers[i], success: false);
		}
		HostPeerRegistry.SweepExpiredRecovery();
		// StreamInbox на хосте не имеет потребителя (см. DrainStreamInboxOnHost) —
		// дренируем, чтобы клиент не копил кадры до OOM
		int droppedStreamFrames = Net != null && Net.IsHost ? Net.DrainStreamInboxOnHost() : 0;
		if (droppedStreamFrames > 0)
		{
			MpLog.Error($"RX-STREAM-DISCARDED: хост отбросил {droppedStreamFrames} кадр(ов) kind=2 — на хосте их читать некому");
		}
	}

	// Хост, раз в 3 с: время, надгробия маршрутов, состояние сигналов; реже — версии объектов
	// (каждый 7-й такт) и сверка парка/зданий (каждый 5-й).
	private void TickHostHeartbeat()
	{
		if (Net.IsHost && Time.unscaledTime - _lastTimeSyncHeartbeat > 3f)
		{
			_lastTimeSyncHeartbeat = Time.unscaledTime;
			_guestCatchUp.SendRouteTombstones();
			BroadcastTimeSyncIfHost();
			_versionSyncCounter++;
			if (_versionSyncCounter >= 7)
			{
				_versionSyncCounter = 0;
				FrameWatch.TickTimed("VersionSync", () =>
				{
					CommandPipeline.SendVersionSync(Net, 0, null);
				});
			}
			FrameWatch.TickTimed("SignalStateSync", () =>
			{
				SignalSync.TickStateSync(Net);
			});
		}
	}

	// Разбор входящих сообщений, не больше 100 за кадр. Возвращает число разобранных.
	private int PumpInbox()
	{
		string json = null;
		int inboxMessagesProcessed = 0;
		// голова парковки pump дочитывается РАНЬШЕ Inbox (придержанные при
		// входе сообщения старее всего свежего) — но тем же конвейером, что и Inbox
		// во время джойна Inbox+бинарные чанки разбирает ТОЛЬКО pump-поток SaveSync:
		// флаг перечитается на каждой итерации, чтобы смена владельца была видна сразу
		while (inboxMessagesProcessed < 100
			&& Net != null
			&& (_saveSync == null || !_saveSync.PumpOwnsInbox)
			&& (NetSession.TryDequeueParkedHead(out json) || NetSession.TryDequeueInbox(out json)))
		{
			inboxMessagesProcessed++;
			if (!ProcessInboxMessage(json))
			{
				break;
			}
		}
		return inboxMessagesProcessed;
	}

	// Одно сообщение: фильтры -> (хост) ворота и открытие операции -> Handle -> закрытие
	// операции / учёт подтверждения. false = Handle() синхронно завершил сессию
	// (SessionClosing/HandleHostDisconnected), разбор очереди надо прекратить.
	private bool ProcessInboxMessage(string json)
	{
		if (!TryDecodeInboxMessage(ref json, out var message, out int peerKey))
		{
			return true;
		}
		bool isHostCommand = Net.IsHost && OperationStreams.IsCommand(message.Type);
		if (isHostCommand && !HostCommandAdmitted(message, peerKey, json))
		{
			return true;
		}
		if (HostDropsUnadmitted(message, isHostCommand, peerKey))
		{
			return true;
		}
		bool isWorldConfirmation = !Net.IsHost && message.OpSeq != 0 && IsWorldConfirmation(message);
		if (isHostCommand)
		{
			if (!BeginHostOperation(message, peerKey, json))
			{
				return true;
			}
		}
		else if (isWorldConfirmation)
		{
			MpOpContext.BeginApply();
		}
		bool handleSucceeded = true;
		try
		{
			Handle(message, peerKey);
		}
		catch (Exception handleError)
		{
			MpLog.Error($"Handle({message.Type}) failed: {handleError}");
			handleSucceeded = false;
		}
		if (Net == null)
		{
			// пост-обработка операции обращается к Net — выходим без неё
			return false;
		}
		if (!Net.IsHost && handleSucceeded
			&& (message.Type == MsgType.TrackBuildConfirmed
				|| message.Type == MsgType.BuildConfirmed
				|| message.Type == MsgType.VehicleLifecycle))
		{
			GuestConfirmations.Poke();
			if (message.Type == MsgType.TrackBuildConfirmed)
			{
				try
				{
					_conveyorSync.WakeParkedSpawns();
				}
				catch (Exception wakeError)
				{
					MpLog.Dbg($"ModEntry.ProcessInboxMessage: _conveyorSync.WakeParkedSpawns failed: {wakeError.Message}");
				}
			}
		}
		if (isHostCommand)
		{
			CompleteHostOperation(message, peerKey, json, handleSucceeded);
		}
		// только для подтверждений мира: ApplyDeferred переживает только сообщение-подтверждение
		// (BeginApply сбрасывает флаг только у таких типов). Без этой проверки
		// протухший флаг загонял в deferred-очередь ЛЮБЫЕ клиентские сообщения
		// (TimeSync, курсоры, TrackBuildConfirmed хоста) — они применялись
		// повторно и забивали cap-64
		if (isWorldConfirmation)
		{
			// и при исключении в хендлере подтверждение могло примениться наполовину:
			// передаём фактический результат — handledOk=false уводит клиент в
			// BreakClientApply (как симметричный сбой на хосте уходит в Rollback/MpTaint);
			// тихий пропуск не снимал pending-команду и не двигал ClientWorldSeq
			FinishClientConfirmation(message, json, handleSucceeded);
		}
		return true;
	}

	// Разбор и фильтры входящего кадра. false = кадр отброшен: чужое поколение сессии,
	// битый JSON, неизвестный тип, устаревший снимок или кадр мира, уже лежащий в сейве.
	// json на выходе — без служебного префикса поколения/пира.
	private bool TryDecodeInboxMessage(ref string json, out NetMessage netMessage, out int peerKey)
	{
		netMessage = null;
		int messageGeneration = NetSession.ParseGenerationAndPeerTag(ref json, out peerKey);
		if (messageGeneration >= 0 && messageGeneration != NetSession.CurrentGeneration)
		{
			return false;
		}
		if (json == null || json.Length > NetSession.InboundJsonMaxBytes)
		{
			return false;
		}
		try
		{
			netMessage = MpJson.Deserialize<NetMessage>(json);
		}
		catch (Exception swallowed)
		{
			MpLog.WorldFault("ModEntry.TryDecodeInboxMessage: MpJson.Deserialize", swallowed);
			return false;
		}
		if (!Net.IsHost)
		{
			_lastHostRxAt = Time.unscaledTime;
		}
		if (netMessage == null || !Enum.IsDefined(typeof(MsgType), netMessage.Type))
		{
			MpLog.Error("RX: null/invalid message, skipping");
			return false;
		}
		if (!Net.IsHost && netMessage.CaptureSeq != 0)
		{
			if (StaleGuard.IsStale(netMessage.Type, netMessage.WorldInstanceId, netMessage.CaptureSeq))
			{
				MpLog.Dbg($"STALE: {netMessage.Type} seq={netMessage.CaptureSeq} — отброшен");
				return false;
			}
			StaleGuard.Accept(netMessage.Type, netMessage.WorldInstanceId, netMessage.CaptureSeq);
		}
		// полоса World — метрика порядка + граница сейва.
		// WLSeq строгая монотонность = детектор регрессий (ORDER-GAP).
		// WorldSeq <= S (сейва, из которого загрузились) = кадр уже в сейве
		if (!Net.IsHost && MessageClassification.IsWorldLane(netMessage.Type))
		{
			NetSession.NoteWorldFrameClient(netMessage.WLSeq ?? 0);
			if (NetSession.SkipWorldSeqUpTo > 0
				&& netMessage.WorldSeq != 0
				&& netMessage.WorldSeq <= NetSession.SkipWorldSeqUpTo
				&& !IsServiceWorldType(netMessage.Type))
			{
				NetSession.NoteBoundarySkip();
				return false;
			}
		}
		return true;
	}

	// Хост разбирает только сообщения соединения, прошедшего Hello (допуск ставится в
	// OnClientJoined): подключившееся без Hello получало полные снимки производства,
	// статистики, конвейеров, контрактов и авторства по своим запросам. Поток входа
	// (Hello, запрос сейва, отказ от приёма) идёт как прежде, команды — через ворота
	// HostCommandAdmitted. isHostCommand уже включает «мы хост»
	private static bool HostDropsUnadmitted(NetMessage netMessage, bool isHostCommand, int peerKey)
	{
		if (!Net.IsHost || isHostCommand || MessageClassification.IsPumpFlow(netMessage.Type)
			|| NetSession.AcceptsSessionState(peerKey))
		{
			return false;
		}
		// OnJoinPeerDisconnected снимает допуск и может начать эпизод ожидания раньше,
		// чем PumpInbox разберёт уже пришедший PlayerLeaving. Это уведомление об уходе,
		// а не состояние мира: даём ему дойти, чтобы снять ложную паузу 120 с.
		if (netMessage.Type == MsgType.PlayerLeaving && HostPeerRegistry.Find(peerKey)?.RecoveringUntil > 0)
		{
			MpLog.Info($"PLAYER-LEAVING: admitted after disconnect episode start (peer {peerKey})");
			return false;
		}
		NoteUnadmitted(netMessage.Type, peerKey);
		return true;
	}

	// Общие ворота входящей команды и deferred-повтора: payload-капы
	// BuildIntent/ReferencePayloadOverCap и чужой WorldInstanceId. Ни один из
	// этих случаев не должен доходить до Handle.
	internal static HostCommandGateVerdict CheckHostCommandGate(NetMessage netMessage)
	{
		if (CommandPayloadLimits.BuildIntentPayloadOverCap(netMessage) || CommandPayloadLimits.ReferencePayloadOverCap(netMessage)
			|| CommandPayloadLimits.CommandPayloadOverCap(netMessage))
		{
			return HostCommandGateVerdict.PayloadOverCap;
		}
		if (!string.IsNullOrEmpty(netMessage.WorldInstanceId)
			&& Net != null && Net.IsHost
			&& netMessage.WorldInstanceId != MultiplayerState.WorldInstanceId)
		{
			return HostCommandGateVerdict.ForeignWorld;
		}
		return HostCommandGateVerdict.Allowed;
	}

	// Хост: можно ли сейчас вообще принимать команду. false = команда отклонена
	// (идёт восстановление мира / вход не завершён) либо придержана до готовности пира.
	// VT205-06: nonce команды обязан совпадать с nonce потока, зарегистрированного
	// за пиром в HostPeerRegistry/OperationStreams. Чужой nonce раньше не отвергался
	// (Resolve падал в поток отправителя), и его echo подтверждало чужие pending-операции.
	internal static bool HasCanonicalPeerNonce(NetMessage netMessage, int peerKey, out string canonicalNonce)
	{
		canonicalNonce = null;
		if (netMessage == null || peerKey == 0)
		{
			return false;
		}
		var peer = HostPeerRegistry.Find(peerKey);
		string peerNonce = peer?.JoinNonce;
		if (string.IsNullOrEmpty(peerNonce)
			|| !string.Equals(peerNonce, netMessage.JoinNonce, StringComparison.Ordinal)
			|| !OperationStreams.IsNonceOfPeer(peerKey, peerNonce))
		{
			return false;
		}
		canonicalNonce = peerNonce;
		return true;
	}

	private static bool HostCommandAdmitted(NetMessage netMessage, int peerKey, string json)
	{
		// Нулевой ключ транспорт на хосте не выдаёт (AllocPeerKey >= 1): peerKey=0 бывает
		// только у кадра с неразобранным тегом gen|peer| (ParseGenerationAndPeerTag -> -1).
		// Раньше такой кадр допускался как команда «самого хоста» (атрибуция MainRecord).
		// Отказ без ack: адресат неизвестен, а SendAck по нулю ушёл бы бродкастом
		// чужим клиентам. Fail-closed — как ActorCompany/SendFile для неидентифицированного пира.
		if (peerKey == 0)
		{
			MpLog.Error($"OPSTREAM: command {netMessage.Type} seq={netMessage.OpSeq} from unidentified peer (unparsed gen|peer| tag) — rejected");
			return false;
		}
		if (MpTaint.CommandsBlocked)
		{
			MpLog.Info($"OPSTREAM: command {netMessage.Type} rejected — world recovery in progress");
			CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq);
			return false;
		}
		// Команда с массивами за потолком — crafted-вход: отказ ДО фазы пира и
		// буферизации гейта входа (придержанная команда применилась бы позже тем же
		// линейным проходом по всем зданиям). Клиент откатывает свой оптимизм по ack.
		// BuildIntent — препятствия, рельеф и рельсы; разворот конвейеров и провода —
		// ссылки, по каждой из которых команда ходила по всем зданиям мира
		HostCommandGateVerdict gate = CheckHostCommandGate(netMessage);
		if (gate == HostCommandGateVerdict.PayloadOverCap)
		{
			MpLog.Info(
				$"PAYLOAD-DENIED: {netMessage.Type} seq={netMessage.OpSeq} from peer {peerKey} — client arrays over cap, rejecting");
			CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq);
			return false;
		}
		if (gate == HostCommandGateVerdict.ForeignWorld)
		{
			MpLog.Error($"OPSTREAM: command from foreign world {netMessage.WorldInstanceId}, rejecting");
			CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq);
			return false;
		}
		var peer = HostPeerRegistry.Find(peerKey);
		if (!HostPeerCommandIdentityAllowed(netMessage, peer, peerKey))
		{
			return false;
		}
		bool peerReady = peer != null && peer.Phase == HostPeerPhase.Ready;
		if (SessionController.CanSubmitCommands && peerReady)
		{
			return true;
		}
		if (SessionController.CanSubmitCommands && peer != null && peer.Phase == HostPeerPhase.WaitingReady)
		{
			if (JoinGateBuffer.TryAdd(peerKey, json))
			{
				MpLog.Info(
					$"JOIN-GATE: command {netMessage.Type} seq={netMessage.OpSeq} from peer {peerKey} "
						+ "buffered (peer phase=WaitingReady) — применится по готовности");
			}
			else
			{
				CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq);
			}
		}
		else
		{
			MpLog.Info(
				$"JOIN-GATE: command {netMessage.Type} seq={netMessage.OpSeq} from peer {peerKey} rejected — join not finished "
					+ $"(session={SessionController.State}, peer phase={peer?.Phase.ToString() ?? "unknown"})");
			CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq);
		}
		return false;
	}

	private static bool HostPeerCommandIdentityAllowed(NetMessage netMessage, HostPeerState peer, int peerKey)
	{
		if (peer != null)
		{
			if (!HostCommandActorFieldsMatch(netMessage, peer))
			{
				MpLog.Info($"ACTOR-DENIED: {netMessage.Type} seq={netMessage.OpSeq} from peer {peerKey} claims a foreign actor/company field");
				CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq, "no_company_assignment");
				return false;
			}
			if (string.IsNullOrEmpty(peer.JoinNonce)
				|| !string.Equals(netMessage.JoinNonce, peer.JoinNonce, StringComparison.Ordinal))
			{
				MpLog.Info($"OPSTREAM: command {netMessage.Type} seq={netMessage.OpSeq} from peer {peerKey} rejected — nonce is not the peer's canonical nonce");
				CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq, "apply_error");
				return false;
			}
		}
		if (!HasCanonicalPeerNonce(netMessage, peerKey, out _))
		{
			MpLog.Info($"OPSTREAM: command {netMessage.Type} seq={netMessage.OpSeq} from peer {peerKey} rejected — nonce is not bound to this peer");
			CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq);
			return false;
		}
		return true;
	}

	// Живая команда: клиентские actor/company-поля обязаны совпадать с компанией,
	// назначенной хосту этому пиру. Сами обработчики всё равно берут актора из
	// HostPeerRegistry; отказ здесь — явный fail-closed вместо тихого игнора подделки.
	private static bool HostCommandActorFieldsMatch(NetMessage msg, HostPeerState peer)
	{
		if (msg == null || peer == null || string.IsNullOrEmpty(peer.CompanyGuid))
		{
			return true;
		}
		var actor = CompanyRegistry.ByGuid(peer.CompanyGuid);
		if (actor == null)
		{
			return true;
		}
		if (msg.CompanyId != 0 && msg.CompanyId != actor.CompanyId)
		{
			return false;
		}
		if (msg.HqCompanyId != 0 && msg.HqCompanyId != actor.CompanyId)
		{
			return false;
		}
		if (msg.Type == MsgType.VehiclePurchaseIntent && msg.Vehicle != null
			&& msg.Vehicle.CompanyId != 0 && msg.Vehicle.CompanyId != actor.CompanyId)
		{
			return false;
		}
		if (!string.IsNullOrEmpty(msg.ContractActorGuid)
			&& !string.Equals(msg.ContractActorGuid, actor.Guid, StringComparison.Ordinal))
		{
			return false;
		}
		if (!string.IsNullOrEmpty(msg.CompanyGuid)
			&& !string.Equals(msg.CompanyGuid, actor.Guid, StringComparison.Ordinal))
		{
			return false;
		}
		return true;
	}

	// Хост: открыть операцию для команды — дубликаты (OperationStreams),
	// сверка версий объектов, затем контекст операции + буфер исходящих + журнал мутаций.
	// false = команда не исполняется (ack уже отправлен, где он нужен).
	private static bool BeginHostOperation(NetMessage netMessage, int peerKey, string json)
	{
		// VT205-17: клиентский WorldSeq не доверенный — обнуляем до любых чтений/эха
		// (sendToHostRaw/старый клиент мог прислать long.MaxValue). Настоящий номер
		// назначается OperationStreams.Complete и рестампится EndOpBuffer при публикации.
		MpOpContext.ClearClientWorldSeq(netMessage);
		// Номер операции обязан помещаться в младшие 40 бит: идентификатор денежной записи
		// собирается как «игрок << 40 | номер», и номер со старшими битами накладывался на
		// уже проведённую запись — платёж считался сделанным, а покупка уходила бесплатно
		if ((netMessage.OpSeq >> 40) != 0)
		{
			MpLog.Error($"OPSTREAM: command {netMessage.Type} seq={netMessage.OpSeq} out of range, rejecting");
			CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq);
			return false;
		}
		// VT205-06: перед Begin ещё раз сверяем nonce с каноническим (между воротами и
		// Begin мог пройти re-Hello того же пира), а ActorPlayerId штампуем серверным
		// значением потока: echo/подтверждения несут актёра-отправителя, а не заявку клиента.
		if (!HasCanonicalPeerNonce(netMessage, peerKey, out string canonicalNonce))
		{
			MpLog.Info($"OPSTREAM: command {netMessage.Type} seq={netMessage.OpSeq} from peer {peerKey} lost its canonical nonce before Begin — rejected");
			CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq);
			return false;
		}
		netMessage.JoinNonce = canonicalNonce;
		netMessage.ActorPlayerId = OperationStreams.PlayerIdOf(peerKey);
		var verdict = OperationStreams.Begin(peerKey, canonicalNonce,
			netMessage.OpSeq, OperationStreams.HashOf(json), out long opWorldSeq);
		if (verdict == OperationStreams.Verdict.DuplicatePending)
		{
			MpLog.Info($"OPSTREAM gate: {netMessage.Type} seq={netMessage.OpSeq} concurrent duplicate (no ack)");
			return false;
		}
		if (verdict != OperationStreams.Verdict.Proceed)
		{
			MpLog.Info($"OPSTREAM gate: {netMessage.Type} seq={netMessage.OpSeq} -> {verdict} (skipped)");
			long worldSeq = (verdict == OperationStreams.Verdict.DuplicateApplied && opWorldSeq != 0)
				? opWorldSeq
				: OperationStreams.WorldSeq;
			string reasonId = verdict == OperationStreams.Verdict.DuplicateRejected
				? RejectReasonCodes.IdOf(OperationStreams.ReasonOf(peerKey, canonicalNonce, netMessage.OpSeq))
				: null;
			int ackCode = CommandPipeline.AckCodeOf(verdict);
			if (ackCode >= 0)
			{
				CommandPipeline.SendAck(Net, peerKey, netMessage, ackCode, worldSeq, reasonId);
			}
			return false;
		}
		var plannedTouched = ObjectVersions.PlannedTouchedOf(netMessage);
		string mismatchedKey = CommandPipeline.FindVersionMismatch(plannedTouched, netMessage);
		if (mismatchedKey != null)
		{
			MpLog.Info(
				$"OPSTREAM needs-refresh: {netMessage.Type} seq={netMessage.OpSeq} key={mismatchedKey} "
					+ $"expected={CommandPipeline.ClientVersionOf(netMessage, mismatchedKey)} actual={ObjectVersions.Get(mismatchedKey)}");
			OperationStreams.ForgetOp(peerKey, canonicalNonce, netMessage.OpSeq);
			CommandPipeline.SendVersionSync(Net, peerKey, plannedTouched);
			CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.NeedsRefresh, OperationStreams.WorldSeq);
			return false;
		}
		MpOpContext.BeginOp(netMessage.OpSeq, peerKey, netMessage.ActorPlayerId, canonicalNonce, opWorldSeq);
		MpOpContext.SetPlannedTouched(plannedTouched);
		NetSession.BeginOpBuffer();
		MutationJournal.Open();
		return true;
	}

	// Хост: закрыть операцию после Handle — отложить, применить (журнал + выпуск буфера
	// исходящих) или отклонить (буфер выбросить, при сбое откатить мир) и отправить ack.
	// Сама пост-обработка под защитой: исключение в Complete/EndOpBuffer/Append раньше
	// оставляло журнал мутаций открытым и обходило И Rollback, И MpTaint — мутированный
	// мир без отката и пометки. Теперь в catch достраивается та же лестница «откат,
	// иначе тайнт» и отправляется терминальный ack Rejected, а Close гарантирован finally.
	private static void CompleteHostOperation(NetMessage netMessage, int peerKey, string json, bool handleSucceeded)
	{
		// true = судьба операции уже решена общим путём (отложена/опубликована/откатана/
		// помечена тайнтом либо отклонена без отката) — аварийной сетке пересматривать её
		// нельзя: повторный Rollback удвоил бы возвраты денег и постройки
		bool outcomeSettled = false;
		try
		{
			var applyResult = MpOpContext.ResolveResult(handleSucceeded);
			bool operationApplied = applyResult == ApplyResult.Applied;
			bool operationFailed = applyResult == ApplyResult.Failed;
			if (applyResult == ApplyResult.Applied)
			{
				MpLog.Info($"OP op={netMessage.OpSeq} {netMessage.Type} APPLIED");
				// VT205-24: команды без собственных NoteTouched (TrackBuildConfirmed,
				// DemolishConfirmed, TNTIntent, VehiclePurchaseIntent) всё равно
				// бампят заявленные ключи — иначе ExpectedKeys/needs-refresh для них
				// были вакуумны. Свои NoteTouched остаются точнее и идут в тот же набор.
				MpOpContext.NotePlannedTouchedAsActual();
				ObjectVersions.BumpAll(MpOpContext.ActualTouched, netMessage.JoinNonce);
			}
			if (applyResult == ApplyResult.Deferred)
			{
				DeferHostOperation(netMessage, peerKey, json);
				outcomeSettled = true;
				return;
			}
			if (MpOpContext.RejectedThisOp && !operationFailed)
			{
				MpLog.Info($"OPSTREAM op seq={netMessage.OpSeq} ({netMessage.Type}) REJECTED by handler: {MpOpContext.RejectReason}");
			}
			else if (MpOpContext.PartialApply)
			{
				MpLog.Info(
					$"OPSTREAM op seq={netMessage.OpSeq} ({netMessage.Type}) PARTIAL apply "
						+ $"(state published, seq kept): {MpOpContext.PartialReason}");
			}
			else if (!handleSucceeded)
			{
				MpLog.Info($"OPSTREAM op seq={netMessage.OpSeq} ({netMessage.Type}) handler exception (state published, seq kept)");
			}
			string operationReason = operationApplied ? null : (MpOpContext.PartialReason ?? MpOpContext.RejectReason);
			int operationReasonCode = RejectReasonCodes.CodeOf(operationReason);
			// Снимок доверенного актора ДО EndOp: в журнал не должен попасть
			// клиентский JSON как источник актора/плательщика.
			var journalActor = MpOpContext.CaptureJournalActor();
			MpOpContext.EndOp();
			if (operationApplied)
			{
				json = OpJournal.TextOf(netMessage, json);
			}
			CommandPipeline.BeforeFinishStep("complete");
			OperationStreams.Complete(peerKey, netMessage.JoinNonce, netMessage.OpSeq,
				operationApplied, out var appliedWorldSeq, operationReasonCode);
			if (operationApplied)
			{
				// успех записан — откат больше невозможен
				outcomeSettled = true;
				// журнал без этой записи воспроизвёл бы мир с дырой: сбрасывается, остаётся последний сейв
				CommandPipeline.AfterCommit("journal", netMessage.OpSeq,
					() => OpJournal.Append(appliedWorldSeq, json, journalActor), OpJournal.ResetWorld);
				// заглушки-замены, отложенные применением этой команды, — в журнал СТРОКОЙ после
				// записи самой команды: иначе краш-реплей применял бы их до сноса на занятых клетках
				VoxelTycoonMP.Patches.TrackBuildSync.FlushDeferredRebuildJournals();
				CommandPipeline.AfterCommit("publish", netMessage.OpSeq, () => NetSession.EndOpBuffer(flush: true, appliedWorldSeq),
					() => NetSession.EndOpBuffer(flush: false, 0));
			}
			else
			{
				// отклонённая (не Failed) операция общим путём не откатывается — сетке тоже нельзя
				outcomeSettled = !operationFailed;
				NetSession.EndOpBuffer(flush: false, 0);
				// отказ/откат: заглушки этой команды в журнал не идут
				VoxelTycoonMP.Patches.TrackBuildSync.DiscardDeferredRebuildJournals();
				if (operationFailed)
				{
					// помечаем исход ДО лестницы: сама она не бросает (Rollback глотает
					// внутренние сбои, MpTaint ставит Active до рискованных вызовов), а сбой
					// лога/уведомления после не должен заставлять сетку откатывать повторно
					outcomeSettled = true;
					if (MutationJournal.Rollback())
					{
						MpLog.Info($"OPSTREAM op seq={netMessage.OpSeq} rolled back — honest failure, nothing published");
						CommandPipeline.NotifyRolledBack();
					}
					else
					{
						MpTaint.Begin(
							$"операция {netMessage.Type} seq={netMessage.OpSeq} изменила мир и упала, откат не удался: "
								+ $"{MpOpContext.PartialReason ?? MpOpContext.RejectReason ?? "исключение"}");
					}
				}
			}
			CommandPipeline.SendAck(Net, peerKey, netMessage,
				operationApplied ? NetSession.OpResultCodes.Ok : NetSession.OpResultCodes.Rejected, appliedWorldSeq, operationReason);
		}
		catch (Exception postError)
		{
			try
			{
				// терминальная уборка независимо от места сбоя; идемпотентна — EndOpBuffer(false)
				// над уже разобранным буфером и повторный EndOp ничего не делают (EndOp дважды
				// зовётся и обычным путём отложенных повторов, см. ExecuteGatedRetry).
				// Своя защита: бросившая один раз EndOpBuffer не должна сорвать и лестницу ниже
				NetSession.EndOpBuffer(flush: false, 0);
				MpOpContext.EndOp();
			}
			catch (Exception cleanupError)
			{
				MpLog.Error($"OPSTREAM op seq={netMessage.OpSeq} post-processing cleanup failed: {cleanupError.Message}");
			}
			MpLog.Error($"OPSTREAM op seq={netMessage.OpSeq} ({netMessage.Type}) post-processing failed: {postError}");
			// записи-замены этой операции не должны переживать аварийную пост-обработку: при
			// откате мира (не settled) они откатились вместе с ним, а выброс между
			// outcomeSettled и Discard общего пути (EndOpBuffer) оставлял бы их в очереди —
			// пережившая откат запись ушла бы в журнал СЛЕДУЮЩЕЙ применённой команды и
			// разошлась с миром при краш-реплее. Не бросает: Count + MpLog (сквозной
			// try/catch) + Clear — контракт лестницы ниже сохраняется
			VoxelTycoonMP.Patches.TrackBuildSync.DiscardDeferredRebuildJournals();
			if (!outcomeSettled)
			{
				// та же лестница, что у общего пути сбоя: без неё исключение оставляло
				// журнал открытым, а мутированный мир — без отката и пометки. Сама она
				// не бросает: Rollback глотает внутренние сбои, MpTaint ставит Active
				// до первого рискованного вызова, MpLog — сквозной try/catch
				if (MutationJournal.Rollback())
				{
					MpLog.Info($"OPSTREAM op seq={netMessage.OpSeq} rolled back — post-processing failure");
					CommandPipeline.NotifyRolledBack();
				}
				else
				{
					MpTaint.Begin(
						$"пост-обработка операции {netMessage.Type} seq={netMessage.OpSeq} изменила мир и упала, откат не удался: {postError.Message}");
				}
			}
			// аварийный путь заканчивается тем же терминальным ack, что и обычный: во всех
			// достижимых сюда ветках операция в итоге НЕ применена (откат/тайнт/отказ
			// с выброшенным буфером), а ack общего пути не отправлялся — он последний
			// оператор try и сам не бросает. Без этого клиент выясняет исход лишь таймаутом
			// Unknown (5–30с) и опросом OutcomeQuery. Причина — переживающий EndOp исход
			// операции, иначе generic apply_error
			CommandPipeline.RejectAbandoned(Net, peerKey, netMessage);
		}
		finally
		{
			MutationJournal.Close();
		}
	}

	// Попытка не удалась из-за недостающей зависимости: команда ждёт в очереди, а если та полна — отклоняется.
	private static void DeferHostOperation(NetMessage netMessage, int peerKey, string json)
	{
		NetSession.EndOpBuffer(flush: false, 0);
		MpOpContext.EndOp();
		OperationStreams.Defer(peerKey, netMessage.JoinNonce, netMessage.OpSeq);
		if (!HostDeferredCommands.Enqueue(json, netMessage, peerKey, Time.unscaledTime))
		{
			OperationStreams.Complete(peerKey, netMessage.JoinNonce, netMessage.OpSeq, applied: false, out var rejectedWorldSeq,
				RejectReasonCodes.CodeOf(MpOpContext.RejectReason ?? MpOpContext.PartialReason));
			CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, rejectedWorldSeq,
				MpOpContext.RejectReason ?? MpOpContext.PartialReason);
		}
		// команда не применена — заглушки, возникшие при её попытке, откатываются вместе с ней
		VoxelTycoonMP.Patches.TrackBuildSync.DiscardDeferredRebuildJournals();
	}

	// Клиент: подтверждение мира обработано без исключения — сломанное применение уводит
	// в восстановление, чистое снимает ожидающую команду и двигает WorldSeq, отложенное
	// встаёт в очередь повторного применения.
	private static void FinishClientConfirmation(NetMessage netMessage, string json, bool handledOk)
	{
		if (MpOpContext.ResolveResult(handledOk) == ApplyResult.Failed)
		{
			WorldRecovery.BreakClientApply(MpOpContext.PartialReason ?? MpOpContext.RejectReason ?? "apply error");
		}
		if (!MpOpContext.RejectedThisOp && !MpOpContext.ApplyDeferred && !MpOpContext.PartialApply && !WorldRecovery.ClientApplyBroken)
		{
			GuestConfirmations.Poke();
			if (PendingCommands.IsOwnConfirmation(netMessage, MultiplayerState.ClientJoinNonce, MultiplayerState.MyPlayerId))
			{
				PendingCommands.OnConfirmed(netMessage.OpSeq, netMessage.Type);
			}
			if (netMessage.WorldSeq > MultiplayerState.ClientWorldSeq)
			{
				MultiplayerState.ClientWorldSeq = netMessage.WorldSeq;
			}
		}
		else if (!Net.IsHost && MpOpContext.ApplyDeferred)
		{
			MpLog.Dbg($"PENDING apply deferred ({netMessage.Type} seq={netMessage.OpSeq}): {MpOpContext.DeferReason}");
			GuestConfirmations.Enqueue(json);
		}
	}
}
