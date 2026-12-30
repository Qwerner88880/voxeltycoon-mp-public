using System;
using System.IO;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Клиентская сессия: выход, потеря хоста, сброс статики, реконнект-меню, resume-слот, crash-recovery журнала.
public partial class ModEntry
{
	private static bool _resumeInFlight;

	public static void LeaveSession()
	{
		// каждый шаг — в своём try (образец — HandleHostDisconnected и ResetOne): раньше
		// один catch на всё тело позволял исключению в раннем шаге (оверлеи, реестры,
		// статика) пропустить Net.Stop/ResetToSolo/GoToMainMenu — сессия оставалась
		// «живой» при погашенном UI. Внешний try оставлен: кнопки UI ждут без исключений
		try
		{
			// хост разбирает партию тем же путём, что выход в меню (Prefix Helper_GoToMainMenu →
			// CloseLiveSessionBeforeWorldSwitch → EndHosting): чекпоинт сейва, broadcast SessionClosing,
			// resume-слот и снятие паузы дисконнекта. Раньше кнопка «Выйти из сессии» уводила хоста
			// мимо EndHosting: клиенты видели только разрыв соединения (20 с сторож, затем окно
			// реконнекта), а мир и resume-слот не фиксировались. Блок обязан идти ПЕРВЫМ, до
			// Chronicle.Reset() в погашении оверлеев ниже: чекпоинт-мета снимает хвост летописи
			// (MpMeta.MarkSaved → Chronicle.TailJson), и сброс до сейва писал бы мету с пустой
			// хроникой — порядок «сейв → сброс» тот же, что внутри EndHosting (ResetStaticSessionState)
			// и в HandleHostDisconnected (сброс раньше оверлеев). Шаги ниже идемпотентны к EndHosting:
			// Net уже свежий неактивный, Role уже Off — Prefix GoToMainMenu разбор не задвоит
			try
			{
				if (SessionController.Role == SessionRole.Host)
				{
					EndHosting(taintedWorld: MpTaint.Active, worldSwitch: true);
				}
			}
			catch (Exception ex)
			{
				// сбой разбора хостинга не должен рвать общий teardown: сеть/статика ниже чистятся своими шагами
				MpLog.Swallowed("ModEntry.LeaveSession: EndHosting", ex);
			}
			try
			{
				ActionIndicators.Shutdown();
				PresenceMarkers.Shutdown();
				SessionHud.Remove();
				MapOverlayController.Shutdown();
				MpUi.CloseIfOpen<PlayersWindow>();
				MpUi.CloseIfOpen<ChatWindow>();
				MpUi.CloseIfOpen<MpSettingsWindow>();
				ChatLog.Clear();
				Chronicle.Reset();
				CursorSync.ForgetPositions();
				RemoteCursorOverlay.ReleaseTextures();
			}
			catch (Exception ex)
			{
				// выключение индикаторов и курсоров: объекты Unity доразрушатся при смене сцены
				MpLog.Swallowed("ModEntry.LeaveSession: overlays shutdown", ex);
			}
			try
			{
				if (Net != null && Net.IsActive && !Net.IsHost && Net.IsConnected)
				{
					// сеть останавливается ниже в той же процедуре: обычная отправка выбрасывалась
					// остановкой, и хост видел разрыв связи и ждал гостя 120 с
					Net.SendBeforeStop(0, MpJson.Serialize(new NetMessage
					{
						Type = MsgType.PlayerLeaving,
						PlayerName = MpSettings.DisplayName
					}));
				}
			}
			catch (Exception ex)
			{
				// уведомление хоста о выходе не критично: без него хост увидит разрыв соединения
				MpLog.Swallowed("ModEntry.LeaveSession: PlayerLeaving", ex);
			}
			try
			{
				PlayerRegistry.Clear();
				// Unknown/Sent-записи не переживают смену сессии: иначе SendOutcomeQuery
				// слал запросы новому хосту ВЕЧНО (opSeq прошлого хоста у него нет)
				PendingCommands.Reset();
				DepositClaims.Clear();
				ContractRegistry.Clear();
				ContractSync.ResetNotifier();
				ContractBadges.Clear();
			}
			catch (Exception ex)
			{
				MpLog.Swallowed("ModEntry.LeaveSession: registries clear", ex);
			}
			try
			{
				ResetStaticSessionState();
			}
			catch (Exception ex)
			{
				// подсистемные сбросы внутри уже пошаговые (ResetOne) — здесь страхуется верхний уровень
				MpLog.Swallowed("ModEntry.LeaveSession: ResetStaticSessionState", ex);
			}
			MultiplayerState.JoinAttemptId = null;
			MultiplayerState.JoinCancelled = false;
			MultiplayerState.ReconnectMenuHost = null;
			try
			{
				Net?.Stop();
			}
			catch (Exception ex)
			{
				MpLog.Swallowed("ModEntry.LeaveSession: Net.Stop", ex);
			}
			// объект сессии не переживает уход — следующий кадр видел
			// мёртвый Net с IsActive=false и ветки «Net != null» тянулись зря
			Net = null;
			HostPeerRegistry.Clear();
			try
			{
				SessionController.ResetToSolo("leave session");
			}
			catch (Exception ex)
			{
				// сеть уже остановлена: даже при сбое перехода игрок должен уйти в меню,
				// а не остаться в мёртвой сессии
				MpLog.Swallowed("ModEntry.LeaveSession: ResetToSolo", ex);
			}
			try
			{
				Helper.GoToMainMenu();
			}
			catch (Exception ex)
			{
				MpLog.Swallowed("ModEntry.LeaveSession: GoToMainMenu", ex);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"LeaveSession failed: {ex.Message}");
		}
	}

	// Статические буферы/маркеры, живущие дольше сессии: без сброса протекают
	// в следующую сессию (чёрный список ассетов прошлого мира, отложенные
	// команды чужого мира, join-gate буфер ушедшего пира, хостовые значения времени)
	/// <summary>Смена мира клиентом (выход в меню / загрузка другого сейва). Тот же
	/// сброс, что при LeaveSession/HandleHostDisconnected/EndHosting: без него
	/// _pending, LastTouchedByWorldSeq и метрики порядка переживают смену мира, а
	/// новый хост начинает нумерацию opSeq с единицы.</summary>
	internal static void ResetStaticSessionStateForClientWorldSwitch()
	{
		try
		{
			ResetStaticSessionState();
			LastTouchedByWorldSeq.Clear();
		}
		catch (Exception ex)
		{
			MpLog.Error($"ResetStaticSessionStateForClientWorldSwitch failed: {ex.Message}");
		}
	}

	// Конец хостинга в том же мире: записи пиров и их потоки операций не переживают
	// закрытую сессию. Без этого при повторном включении передачи пиры прошлой сессии
	// считались игроками («мир полон»), а их потоки оставались открытыми
	private static void ForgetClosedSessionPeers()
	{
		var peerKeys = HostPeerRegistry.AllPeerKeys();
		for (int i = 0; i < peerKeys.Count; i++)
		{
			OperationStreams.ForgetPeer(peerKeys[i]);
		}
		HostPeerRegistry.Clear();
	}

	internal static void RunResetStep(string name, Action reset)
	{
		try
		{
			reset();
		}
		catch (Exception resetError)
		{
			MpLog.Dbg($"ResetStaticSessionState: {name} не сброшен: {resetError.Message}");
		}
	}

	private static void ResetStaticSessionState(bool preserveWorldIdentity = false)
	{
		// данные в SessionData очищаются сами; ниже — только то, что так хранить нельзя
		RunResetStep("SessionData", WorldData.EndSession);
		// карта номеров городов принадлежит миру конкретного хоста: при заходе к другому хосту без перезапуска
		// игры старые привязки уводили города нового мира в чужие локальные
		ResetOne("CityIdMap", CityIdMap.Reset);
		ResetOne("ResearchManagerExtensions", ResearchManagerExtensions.InvalidateCache);
		ResetOne("BuildingExtraSync", BuildingExtraSync.ResetMissingCities);
		// живые куски чужих превью путей взяты из пула игры и стоят в мире: после конца сессии их больше
		// некому вернуть
		ResetOne("BuildPreview", () => _instance?._buildPreview?.Dispose());
		ResetOne("CitySync", () => _instance?._citySync?.Reset());
		ResetOne("TrackFloodGuard", TrackFloodGuard.Reset);
		ResetOne("HostRequestThrottle", HostRequestThrottle.Reset);
		ResetOne("TransferPrivacy", TransferPrivacy.Reset);
		ResetOne("SteamAuth.BeginOverride", () => SteamAuth.BeginOverride = null);
		ResetOne("SessionWhitelistAdmitted", SessionWhitelist.ClearAdmitted);
		ResetOne("LogShare", MpLog.DisableShareAndClear);
		ResetOne("LogShareNextAt", () => _nextLogShareAt = 0f);
		ResetOne("AfterVehicleCreated", () => AfterVehicleCreated = null);
		ResetOne("ModStateSync", ModStateSync.Reset);
		ResetOne("ModFieldSync", ModFieldSync.Reset);
		ResetOne("ResyncPendingRefs", () => _resyncPendingRefs = null);
		ResetOne("UnrestorableAssets", _unrestorableAssets.Clear);
		ResetOne("LostResyncObjects", _lostResyncObjects.Clear);
		ResetOne("JoinGateBuffer", _joinGateBuffer.Clear);
		ResetOne("DeferredCommands", _deferredCommands.Clear);
		ResetOne("DeferredConfirmations", _deferredConfirmations.Clear);
		ResetOne("DeferredConfirmWorldIds", _deferredConfirmWorldIds.Clear);
		ResetOne("DeferredConfirmRefs", _deferredConfirmRefs.Clear);
		ResetOne("DeferredConfirmDepKinds", _deferredConfirmDepKinds.Clear);
		ResetOne("DeferredConfirmDepConnections", _deferredConfirmDepConnections.Clear);
		ResetOne("DeferredConfirmFirstAt", _deferredConfirmFirstAt.Clear);
		ResetOne("DeferredRecovery", _deferredRecovery.Clear);
		ResetOne("SaveRequestAt", _saveRequestAt.Clear);
		ResetOne("SaveDialogOpenFor", _saveDialogOpenFor.Clear);
		ResetOne("SaveRequestQueue", () => _instance?._saveRequestQueue.Clear());
		ResetOne("SaveDialogFreshCopy", () => _instance?._saveDialogFreshCopy.Clear());
		// метки троттля join-запросов не переживают смену сессии: первая попытка того же
		// игрока в новой партии — не «повтор в пределах 60 с» (и словарь не копится весь процесс)
		ResetOne("JoinRequestShownAt", _joinRequestShownAt.Clear);
		// хвосты прошлой партии — relay-призраки стройки, хеш флота
		// (ложный мисматч с новым хостом), журнал сноса зависимостей
		// (BindWorld перевязывает его по WorldId, но объект жил зря)
		ResetOne("GhostRelay", () =>
		{
			lock (_ghostRelayLock)
			{
				_ghostRelayLatest.Clear();
			}
		});
		ResetOne("LastGhostRelayFlush", () => _lastGhostRelayFlush = 0f);
		ResetOne("WorldSync", ResetWorldSync);
		ResetOne("RemovalJournal", () => _removalJournal = null);
		ResetOne("TimeSyncState", TimeSyncState.Reset);
		ResetOne("MpOpContext", MpOpContext.EndOp);
		// порядок/граница/парковка не переживают смену сессии; метки касания по
		// worldSeq — тоже: путь входа к новому хосту (сетевой сейв грузится мимо
		// StartNewGame, гард LoadingNetSave глушит world-switch-ветку патча) не
		// звал этот сброс, старые метки переживали мир и навсегда запрещали
		// ReconcileZones сносить «лишние» здания — WORLD-SYNC STUCK
		ResetOne("LastTouchedByWorldSeq", LastTouchedByWorldSeq.Clear);
		ResetOne("NetOrderState", NetSession.ResetOrderState);
		// Реестры и потоки операций принадлежат партии: сбрасываем их здесь,
		// а не только в конкретных lifecycle-ветках. Иначе вход в другой мир
		// другим путём оставлял бы чужие PlayerId/стримы до следующего старта.
		ResetOne("PlayerRegistry", PlayerRegistry.Clear);
		ResetOne("HostPeerRegistry", HostPeerRegistry.Clear);
		ResetOne("OperationStreams", preserveWorldIdentity
			? OperationStreams.ClearSessionPeersPreservingIdentity
			: OperationStreams.OnWorldStarted);
		ResetOne("ParkedHead", () =>
		{
			while (NetSession.TryDequeueParkedHead(out _))
			{
			}
		});
		ResetOne("InboundBudgets", NetSession.ResetInboundBudgets);
		// дедуп-наборы и подсистемные реестры переживали Leave/EndHosting
		// (сброс был только в HandleHostDisconnected): следующий хост с OperationId 1..N
		// прошлого сеанса получал «duplicate, skipping» — его стройки/сносы молча терялись
		ResetOne("MultiplayerState", MultiplayerState.ResetIdentity);
		ResetOne("PingSync", PingSync.Reset);
		ResetOne("PendingCommands", PendingCommands.Reset);
		// каждый сброс — в своём try: раньше цепочка в одном catch молча пропускала
		// девять остальных после первого же исключения — состояние прошлой сессии
		// протекало в следующую (тот самый класс бага, против которого блок стоит)
		void ResetOne(string name, Action reset)
		{
			RunResetStep(name, reset);
		}
		ResetOne("MutationJournal", MutationJournal.Reset);
		// кольцо летописи принадлежит партии: между партиями дизайном выживает только
		// хвост 120 из меты сейва (MpMeta Save) — без сброса здесь события мира X
		// уезжали новым клиентам полным снимком (Hosting.SendChronicleSnapshot)
		ResetOne("Chronicle", Chronicle.Reset);
		// MyCompanyGuid/Snapshot/_pending компании не должны переживать смену сессии (M-76):
		// раньше CompanyClient.Reset звался только в полном teardown
		ResetOne("CompanyClient", CompanyClient.Reset);
		ResetOne("TrackBuildSync", TrackBuildSync.ResetSessionState);
		ResetOne("Permissions", Permissions.Reset);
		ResetOne("RemovalConfirmDialog", RemovalConfirmDialog.Reset);
		ResetOne("TrackSync", TrackSync.ResetSessionState);
		ResetOne("DemolitionSync", DemolitionSync.ResetSessionState);
		ResetOne("SignalSync", SignalSync.Reset);
		// DisabledForSession/итоги урезания-сверки не переживают сессию: один
		// TerrainTrimFailed выключал урезание до перезапуска процесса
		ResetOne("TerrainTrim", TerrainTrim.ResetSessionState);
		ResetOne("RouteEditSync", RouteEditSync.Reset);
		ResetOne("TerrainSync", TerrainSync.ResetInstance);
		ResetOne("WorldRecovery", WorldRecovery.Reset);
		ResetOne("RouteSync", RouteSync.Reset);
		// per-id словари машин и статика TaskStateSync жили до Deinitialize: stale-записи
		// прошлого мира гасили CurrentTask/членство депо машин нового мира до первого флита
		ResetOne("TaskStateSync", TaskStateSync.ResetCache);
		ResetOne("VehicleSync", () => _instance?._vehicleSync?.Reset());
		ResetOne("RemovalFlow", RemovalFlow.OnSessionLost);
		ResetOne("DependencyRegistry", () => _instance?._dependencyRegistry?.Reset());
		// планировщик запросов зависимостей в сброс не входил: in-flight старой сессии
		// (до 32 ключей + worldId) переживал переподключение — до 10 с блокировал новые
		// запросы, затем штрафовал ключи бэкоффом как NoAnswer
		ResetOne("DependencyQueryScheduler", () => _instance?._depQueryScheduler?.Reset());
		// кэши состояний устройств/троттлы ресинков и дедуп-ключи статистики тоже
		// привязаны к миру: без сброса id зданий/городов нового мира совпадали
		// со старыми и дельты терялись/дублировались
		ResetOne("ProductionSync", ProductionSync.ResetSessionState);
		ResetOne("StatsSync", StatsSync.ResetCache);
		// отложенные дороги роста городов не переживают сессию: ссылки на Road прошлого
		// мира держались до первого тика нового хостинга (снимались бы как destroyed)
		ResetOne("CityGrowthSync", CityGrowthSync.Reset);
	}

	private static void ResetWorldSync()
	{
		WorldSyncHost.Reset();
		WorldSyncClient.Reset();
		StateHeal.Reset();
		BuildingResyncRequests.Reset();
		WorldSyncStats.Reset();
	}

	private void HandleHostDisconnected(string messageKey = null)
	{
		try
		{
			MultiplayerState.JoinAttemptId = null;
			MultiplayerState.JoinCancelled = false;
			// все подсистемные сбросы (дедуп/реестры/identity) живут
			// в ResetStaticSessionState — здесь только клиент-специфика передачи
			ResetStaticSessionState();
			try
			{
				_saveSync?.ResetIncomingTransfer();
				_saveSync?.DrainBinaryChunks();
			}
			catch (Exception ex)
			{
				// сброс приёма сейва при потере хоста: передача всё равно мертва вместе с соединением
				MpLog.Swallowed("ModEntry.HandleHostDisconnected: save transfer abort", ex);
			}
		}
		catch (Exception ex)
		{
			// сброс статического состояния при потере хоста: повторная очистка произойдёт в teardown сессии
			MpLog.Swallowed("ModEntry.HandleHostDisconnected: ResetStaticSessionState", ex);
		}
		if (messageKey == "mp_host_closed_session")
		{
			// хост завершил партию штатно: старое окно «вернуться к хосту» не должно
			// пережить это событие и предлагать подключение к закрытой сессии
			MultiplayerState.ReconnectMenuHost = null;
			MultiplayerState.ReconnectMenuUntil = 0f;
		}
		else if (!string.IsNullOrEmpty(NetSession.LastHostAddress))
		{
			OpenReconnectMenuWindow();
		}
		_reconnect.Stop();
		_sessionClosedByHost = false;
		ReconnectOverlay.CloseOverlay();
		try
		{
			CleanupTempNetSave();
		}
		catch (Exception ex)
		{
			// вычистка сетевого сейва передачи: файл останется и будет перезаписан при следующем входе
			MpLog.Swallowed("ModEntry.HandleHostDisconnected: CleanupTempNetSave", ex);
		}
		// сцена меняется синхронно следующим GoToMainMenu: тост в мире не успевает
		// показаться, поэтому сообщение ждёт главное меню (MainMenuEntry.ShowStatus)
		MultiplayerState.PendingNotice = MpStrings.Get(string.IsNullOrEmpty(messageKey) ? "mp_host_left" : messageKey);
		try
		{
			ActionIndicators.Shutdown();
			PresenceMarkers.Shutdown();
			SessionHud.Remove();
			MapOverlayController.Shutdown();
			MpUi.CloseIfOpen<PlayersWindow>();
			MpUi.CloseIfOpen<ChatWindow>();
			ChatLog.Clear();
			Chronicle.Reset();
			CursorSync.ForgetPositions();
			RemoteCursorOverlay.ReleaseTextures();
			PlayerRegistry.Clear();
			// контракты/месторождения/значки не переживают потерю хоста (в LeaveSession
			// эти чистки есть): без явного снятия значки убирались только «залечиванием»
			// ContractBadges.Tick через проглоченные исключения, а реестр контрактов
			// прошлого мира протекал в следующую сессию
			DepositClaims.Clear();
			ContractRegistry.Clear();
			ContractSync.ResetNotifier();
			ContractBadges.Clear();
		}
		catch (Exception ex)
		{
			// выключение индикаторов и курсоров: объекты Unity доразрушатся при смене сцены
			MpLog.Swallowed("ModEntry.HandleHostDisconnected: overlays shutdown", ex);
		}
		try
		{
			Net?.Stop();
		}
		catch (Exception ex)
		{
			// остановка сети при потере хоста: соединение уже мертво, повторная остановка в teardown
			MpLog.Swallowed("ModEntry.HandleHostDisconnected: Net.Stop", ex);
		}
		Net = null;
		SessionController.ResetToSolo("host disconnected");
		Helper.GoToMainMenu();
	}

	/// <summary>дедлайн реконнекта (120с) — тот же путь, что и потеря хоста:
	/// снятие паузы, чистка состояния, выход в меню (раньше оверлей висел вечно).</summary>
	public static void GiveUpReconnect()
	{
		MpLog.Info("RECONNECT: даю вверх (120с) — закрываю сессию");
		MultiplayerState.ClientFrozen = false;
		_instance?._reconnect.Stop();
		ReconnectOverlay.CloseOverlay();
		_instance?.HandleHostDisconnected("mp_reconnect_gaveup");
	}

	public static void AbortReconnectToMenu()
	{
		MultiplayerState.ClientFrozen = false;
		OpenReconnectMenuWindow();
		_instance?.HandleHostDisconnected("mp_left_by_choice");
	}

	public static void PersistResumeSlot()
	{
		// ResumeSlot = последняя партия, которую этот игрок раздавал, а не «текущий загруженный
		// мир»: он переживает New Game, загрузку другого сейва и успешный Return. Меняется только
		// при следующем хостинге/сейве партии или исчезновении файла слота.
		try
		{
			string currentSlotFilename = MpWorldSave.CurrentSlotFilename;
			if (!string.IsNullOrEmpty(currentSlotFilename))
			{
				bool changed = !string.Equals(MpSettings.Data.ResumeSlot, currentSlotFilename, StringComparison.Ordinal);
				MultiplayerState.ResumeHostSlot = currentSlotFilename;
				if (changed)
				{
					MpSettings.Data.ResumeSlot = currentSlotFilename;
					MpSettings.Save();
					MpLog.Info($"RESUME-MENU: host slot '{currentSlotFilename}' persisted");
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"PersistResumeSlot failed: {ex.Message}");
		}
	}

	public static void ResumeMenuBuilt()
	{
		_resumeInFlight = false;
	}

	public static void ResumeParty()
	{
		if (_resumeInFlight)
		{
			return;
		}
		_resumeInFlight = true;
		try
		{
			string slot = MultiplayerState.ResumeHostSlot;
			if (string.IsNullOrEmpty(slot))
			{
				slot = MpSettings.Data.ResumeSlot;
			}
			MultiplayerState.ReconnectMenuUntil = 0f;
			if (string.IsNullOrEmpty(slot))
			{
				_resumeInFlight = false;
				return;
			}
			var metadata = SaveManager.GetAllMetadata<ExtendedSaveMetadata>()
				.Find(x => x.Filename == slot);
			if (metadata == null)
			{
				NotifyStatic(MpStrings.Get("mp_menu_no_saves_short"));
				MpLog.Info($"RESUME: slot '{slot}' not found");
				// слот мёртв и не восстановим — стираем и отпускаем кнопку
				MultiplayerState.ResumeHostSlot = null;
				MpSettings.Data.ResumeSlot = "";
				MpSettings.Save();
				_resumeInFlight = false;
				return;
			}
			// Слот последней партии остаётся и после загрузки/нехватки паков: его заменит
			// следующий хостинг или очистит отсутствие файла.
			EditSaveMetadataWindow.GetPacksForSave(metadata, out var packs, out var missingPacks);
			if (missingPacks.Count > 0)
			{
				EditSaveMetadataWindow.ShowForMissing(metadata, packs, missingPacks);
				MpLog.Info($"RESUME: slot '{slot}' missing {missingPacks.Count} pack(s) — слот сохранён, загрузка не начата");
				_resumeInFlight = false;
				return;
			}
			SessionController.SetHostIntent("resume");
			LoadGameHelper.TryLoad(metadata);
			// TryLoad — void и без исключений: единственный признак, что загрузка реально
			// стартовала, — SaveManager.LoadingMetadata, который SaveManager.Load присваивает
			// ДО смены сцены (сравнение по ссылке отличает наш вызов от застрявшего значения
			// прошлой попытки). «Тихий» возврат = загрузка не началась: слот остаётся,
			// отпускаем кнопку до следующей попытки.
			if (SaveManager.LoadingMetadata != metadata)
			{
				MpLog.Info($"RESUME: TryLoad did not start loading slot '{slot}' — слот сохранён, загрузка не начата");
				_resumeInFlight = false;
				return;
			}
			// Слот не стираем: он переживает успешный Return и падение до старта
			// хостинга; заменит его только следующий хостинг или исчезновение файла.
			MpLog.Info($"RESUME: loading slot '{slot}' with hosting intent");
		}
		catch (Exception ex)
		{
			_resumeInFlight = false;
			MpLog.Error($"ResumeParty failed: {ex.Message}");
		}
	}

	public static void OpenReconnectMenuWindow()
	{
		try
		{
			string lastHostAddress = NetSession.LastHostAddress;
			if (!string.IsNullOrEmpty(lastHostAddress))
			{
				MultiplayerState.ReconnectMenuHost = lastHostAddress;
				MultiplayerState.ReconnectMenuUntil = Time.realtimeSinceStartup + 120f;
				MpLog.Info($"RECONNECT-MENU: window opened for {lastHostAddress} (120s)");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"OpenReconnectMenuWindow failed: {ex.Message}");
		}
	}

	// Кнопка «Переподключиться»: попытка начинается сразу — в том числе для входа,
	// который идёт, но не двигается
	public static void RequestImmediateReconnect()
	{
		var instance = _instance;
		if (instance != null && instance._reconnect.IsActive && instance._reconnect.RequestNow())
		{
			MpLog.Info("RECONNECT: immediate attempt requested by user");
		}
	}

	// Вход, который не закончился (сбой или пауза передачи), бросается ради новой
	// попытки: приём недополученного сейва сброшен, канал передачи закрыт
	public static void AbandonStuckJoin()
	{
		_saveSync?.ResetIncomingTransfer();
	}

	private void TryConvergedClientCacheSave()
	{
		if (!MultiplayerState.ClientCacheEnabled || _convergedSaveAt <= 0f || Time.unscaledTime < _convergedSaveAt)
		{
			return;
		}
		_convergedSaveAt = -1f;
		try
		{
			if (Net == null
				|| !Net.IsActive
				|| Net.IsHost
				|| SessionController.State != SessionState.Ready
				|| string.IsNullOrEmpty(MultiplayerState.CachedSaveFilename))
			{
				return;
			}
			long clientWorldSeq = MultiplayerState.ClientWorldSeq;
			if (clientWorldSeq > 0)
			{
				string fileName = Path.GetFileName(MultiplayerState.CachedSaveFilename);
				MpLog.Info($"CONVERGED-SAVE: сохраняем сошедшийся мир клиента в кэш ({fileName}, hostSeq={clientWorldSeq})");
				SaveManager_Save_Patch.AllowClientCacheSave = true;
				try
				{
					SaveManager.Save("Multiplayer", fileName);
				}
				finally
				{
					SaveManager_Save_Patch.AllowClientCacheSave = false;
				}
				MultiplayerState.CachedSaveFilename = fileName;
				MultiplayerState.CachedSaveWorldSeq = clientWorldSeq;
				MpLog.Info("CONVERGED-SAVE: кэш обновлён — следующий реконнект мгновенный");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ConvergedClientCacheSave: {ex.Message}");
		}
	}

	private void ReplayJournalAfterCrash()
	{
		try
		{
			long lastSavedWorldSeq = MultiplayerState.LastSavedWorldSeq;
			if (Net != null && Net.IsActive && !Net.IsHost)
			{
				return;
			}
			// журнал не привязан к миру: мир без слота (новая игра)
			// пишет в общий «mp.opsjournal» — хвост ЧУЖИХ миров не накладывается на новый
			if (MpWorldSave.CurrentSlotFilename == null)
			{
				// чужой хвост сбрасываем: иначе новые ops нового
				// мира ложились бы поверх старых seq этого же файла
				OpJournal.ResetWorld();
				// ResetWorld гасит writer'а, а поднимает его только StartWorld:
				// без перезапуска вся первая сессия нового мира жила без краш-журнала —
				// Append молча выбрасывал операции до входа клиента (SaveSync.Pump)
				// или перезагрузки мира уже со слотом
				OpJournal.StartWorld("mp");
				return;
			}
			// пустой журнал — штатный случай, а не дыра: «сохранился и вышел»
			// оставляет 0 строк (TruncateTo на каждом сейве/выходе), сейв до MP —
			// вообще без .opsjournal. Реплеять нечего; раньше пустота падала в
			// ветку «недостоверный» — ResetWorld гасил writer'а (поднимает его
			// только StartWorld: на OnGameStarted или снапшот-сейвом при входе
			// клиента — SaveSync.Pump), и Append молча выбрасывал операции:
			// соло-хост после загрузки/Resume жил без краш-журнала всю сессию —
			// краш терял всё после сейва
			if (OpJournal.FirstCommittedSeq == 0)
			{
				MpLog.Dbg($"OPJOURNAL REPLAY: журнал пуст после seq {lastSavedWorldSeq} — реплеять нечего");
				return;
			}
			// целостность: усечение журнала чужим автосейвом оставляло
			// дыру — применять хвост без середины нельзя (деньги/объекты на пустом месте)
			if (!OpJournal.ReplayCoversFrom(lastSavedWorldSeq))
			{
				MpLog.Error(
					$"OPJOURNAL REPLAY: журнал не продолжает seq сейва {lastSavedWorldSeq} без дыры (первая запись "
						+ $"{OpJournal.FirstCommittedSeq}) — реплей ОТКЛОНЁН, мир остаётся на сейве");
				// недостоверный журнал сбрасываем — новые ops
				// с малыми seq не должны ложиться на отброшенный хвост. ResetWorld гасит
				// писателя, а поднимает его только StartWorld: без перезапуска вся сессия
				// шла без краш-журнала (Append молча выбрасывал операции) — тот же порядок,
				// что у мира без слота выше
				OpJournal.ResetWorld();
				OpJournal.StartWorld(MpWorldSave.CurrentSlotFilename);
				return;
			}
			var entries = OpJournal.LoadDiskReplayEntriesAfter(lastSavedWorldSeq);
			if (entries == null || entries.Count == 0)
			{
				return;
			}
			MpLog.Info($"OPJOURNAL REPLAY: {entries.Count} записей после seq {lastSavedWorldSeq} — применяю (краш-восстановление)");
			ReplayingJournal = true;
			int failed = 0;
			int replayed = 0;
			int numRejected = 0;
			int numDeferred = 0;
			int numPartial = 0;
			foreach (var entry in entries)
			{
				try
				{
					var message = MpJson.Deserialize<NetMessage>(entry.Json);
					if (message != null)
					{
						// Контекст актора — только из доверенного заголовка журнала,
						// клиентские CompanyId/ActorPlayerId/JoinNonce не используем.
						MpOpContext.BeginReplay(message, entry);
						Handle(message);
						replayed++;
						// Reject/Defer в реплее — не тихий успех
						if (MpOpContext.RejectedThisOp)
						{
							numRejected++;
							MpLog.Dbg($"OPJOURNAL REPLAY: запись REJECTED (seq={message.OpSeq})");
						}
						else if (MpOpContext.ApplyDeferred)
						{
							numDeferred++;
							MpLog.Dbg($"OPJOURNAL REPLAY: запись DEFERRED (seq={message.OpSeq})");
						}
						else if (MpOpContext.PartialApply)
						{
							// операция применена не целиком (сбой после мутаций): в итог не попадала,
							// и «ok» печатался по недовосстановленному миру
							numPartial++;
							MpLog.Dbg($"OPJOURNAL REPLAY: запись применена ЧАСТИЧНО (seq={message.OpSeq}): {MpOpContext.PartialReason}");
						}
					}
				}
				catch (Exception ex)
				{
					failed++;
					MpLog.Error($"OPJOURNAL REPLAY: запись не применилась: {ex.Message}");
				}
				finally
				{
					// контекст не закрывался: последний реплейный op
					// оставался «текущим» — хост-локальные действия после реплея не
					// журналировались, не двигали WorldSeq и атрибутировались тому клиенту
					MpOpContext.EndOp();
				}
			}
			ReplayingJournal = false;
			// Идентификаторы восстановленных записей в леджере больше не нужны: реплей идёт
			// подряд и без повторов, а номера операций клиенты начинают заново. Оставшиеся в
			// леджере id отвергали бы новое списание того же игрока с тем же номером как «дубли»:
			// постройка и путь уходили бесплатно, правка рельефа не применялась при ack Ok
			EconomyRouter.Clear();
			// Реплей не проходит OperationStreams.Complete — WorldSeq оставался на
			// уровне автосейва: первая реальная op получала seq хвоста журнала,
			// её Append не флашится (FlushLocked пишет только > _flushedThroughSeq),
			// а OpsAfter смешивал старые и новую записи одного seq
			long replayTailSeq = OpJournal.LastCommittedSeq;
			if (replayTailSeq > OperationStreams.WorldSeq)
			{
				OperationStreams.SeedWorldSeq(replayTailSeq);
				MpLog.Info($"OPJOURNAL REPLAY: WorldSeq поднят до хвоста журнала ({replayTailSeq})");
			}
			// «ok» — только когда мир восстановлен целиком: отказ, откладывание, частичное
			// применение и сбой записи одинаково означают потерю части операции
			int lost = failed + numRejected + numDeferred + numPartial;
			if (lost > 0)
			{
				MpLog.Error(
					$"OPJOURNAL REPLAY: мир восстановлен С ПОТЕРЯМИ — из {entries.Count} записей не применились={failed}, "
						+ $"rejected={numRejected}, deferred={numDeferred}, частично={numPartial} — проверь целостность мира");
			}
			else
			{
				MpLog.Info($"OPJOURNAL REPLAY: ok ({replayed} применено)");
			}
		}
		catch (Exception ex)
		{
			ReplayingJournal = false;
			EconomyRouter.Clear();
			MpLog.Error($"ReplayJournalAfterCrash failed: {ex.Message}");
		}
	}
}
