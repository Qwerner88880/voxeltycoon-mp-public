using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Serialization;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Хост-сессия: старт/стоп хостинга, liveness, уход игроков.
public partial class ModEntry
{
	private static float _nextLivenessCheckAt;

	// общий гейт всех точек входа в мультиплеер (хост/клиент/реконнект): хэш своего файла не совпал
	// с вписанным при сборке (tools/release/stamp_antitamper.ps1) — файл повреждён или изменён
	internal static bool RefuseIfReleaseBlocked()
	{
		if (!AntiTamper.IsTampered)
		{
			return false;
		}
		MpLog.Error("Release file hash mismatch (anti-tamper) — multiplayer refuses to start");
		NotifyStatic(MpStrings.Get("mp_release_tampered"));
		return true;
	}

	public static void BeginHosting(string reason)
	{
		if (RefuseIfReleaseBlocked())
		{
			return;
		}
		if (SessionController.Role == SessionRole.Host)
		{
			MpLog.Info($"BeginHosting ignored: already host (state={SessionController.State})");
			return;
		}
		SessionController.Transition(SessionRole.Host, SessionState.HostStarting, reason);
		// новая сессия хоста начинается с чистого списка игроков (остатки прошлой — призраки-пиры)
		PlayerRegistry.Clear();
		// запись главной компании — с началом хостинга, а не с первым вошедшим гостем
		// (AssignOrProvision): до него MainRecord пуст, и науке хоста в separate
		// некуда записываться
		CompanyRegistry.EnsureMain();
		try
		{
			Net = new NetSession();
			Net.StartHost(NetSession.DefaultPort);
			try
			{
				SteamLobby.HostLobby();
			}
			catch (Exception ex)
			{
				MpLog.Error($"HostLobby failed: {ex.Message}");
			}
			SteamAuth.Initialize((authPeerKey, authHello) =>
			{
				_saveSync.OnSteamAuthenticated(authPeerKey, authHello);
			});
			_saveSync = new SaveSync(Net);
			_saveSync.Start();
			try
			{
				string currentSlotFilename = MpWorldSave.CurrentSlotFilename;
				if (!string.IsNullOrEmpty(currentSlotFilename))
				{
					_saveSync.PrecompressSaveAsync(Path.Combine(SaveManager.SavesDirectory, Path.GetFileName(currentSlotFilename)));
				}
			}
			catch (Exception precompressError)
			{
				MpLog.Dbg($"ModEntry.BeginHosting failed: {precompressError.Message}");
			}
			LoadHostPartyRules();
			try
			{
				MainMenuEntry.Discovery?.Stop();
			}
			catch (Exception discoveryStopError)
			{
				MpLog.Dbg($"ModEntry.BeginHosting: Discovery.Stop failed: {discoveryStopError.Message}");
			}
			MainMenuEntry.Discovery = new AutoDiscovery(MpSettings.DisplayName, Net.HostPort);
			MainMenuEntry.Discovery.Start();
			SessionController.Transition(SessionRole.Host, SessionState.Hosting, $"listener up {Net.HostPort}");
			NotifyStatic(MpStrings.Get("mp_host_started", Net.HostPort));
			// Партия снова хозяйская: сразу возвращаем её в resume-слот, иначе после удачного
			// «Вернуться в партию» слот оставался очищенным до чистого выхода — краш/рестарт
			// снова терял кнопку возврата.
			PersistResumeSlot();
			if (!LiveTest.Active && reason != null && reason.StartsWith("intent:", StringComparison.Ordinal))
			{
				MultiplayerState.RunOnMainThread(VoxelTycoonMP.Ui.HostRoomWindow.Open);
			}
			// после комнаты хоста, чтобы предупреждение оказалось поверх неё
			MultiplayerState.RunOnMainThread(WarnAboutWorldVersion);
		}
		catch (Exception hostingError)
		{
			MpLog.Error($"BeginHosting failed: {hostingError.Message}");
			// как EndHosting: без Stop живой pump-поток SaveSync переживал аварию
			// старта хостинга до следующего успешного хостинга или Deinitialize
			try
			{
				_saveSync?.Stop();
			}
			catch (Exception saveSyncStopError)
			{
				MpLog.Dbg($"ModEntry.BeginHosting: _saveSync.Stop failed: {saveSyncStopError.Message}");
			}
			try
			{
				Net?.Stop();
			}
			catch (Exception cleanupError)
			{
				MpLog.Dbg($"ModEntry.BeginHosting: Net.Stop failed: {cleanupError.Message}");
			}
			Net = new NetSession();
			SessionController.Transition(SessionRole.Off, SessionState.Solo, "host start failed");
			NotifyStatic(MpStrings.Get("mp_host_start_failed", hostingError.Message));
		}
	}

	// Мир начинали на другой версии игры. Первое открытие на новой версии — окно; дальше о том же
	// напоминают уведомление и строка в комнате хоста
	private static void WarnAboutWorldVersion()
	{
		string current = ModCompatibility.GameVersion();
		string saved = WorldVersion.TakeFirstOpening(current);
		if (saved != null)
		{
			MpLog.Info($"WORLD-VERSION: мир сохранён на игре {saved}, открыт на {current}");
			if (!LiveTest.Active)
			{
				MpConfirmDialogs.ShowWorldVersion(saved, current);
			}
		}
		else
		{
			RemindAboutWorldVersion();
		}
	}

	// и хосту, и гостю: гость узнаёт версию мира из скачанного сейва
	private static void RemindAboutWorldVersion()
	{
		string current = ModCompatibility.GameVersion();
		if (WorldVersion.FromOtherGame(current))
		{
			NotifyStatic(MpStrings.Get("mp_world_version_line", WorldVersion.OriginGame, current));
		}
	}

	// Сбой чекпоинта при закрытии партии. За EndHosting с worldSwitch идёт смена сцены в той же
	// стеке вызова: тост в сцене мира гибнет, не успев показаться, — сообщение ждёт следующей
	// сцены (MultiplayerState.PendingNotice). Без смены сцены (закрытие из настроек или списка
	// игроков, хост остаётся в мире) показывается сразу
	private static void ReportCheckpointFailed(bool worldSwitch)
	{
		string message = MpStrings.Get("mp_party_save_failed");
		if (worldSwitch)
		{
			MpLog.Error("EndHosting: party checkpoint failed before a world switch — the notice waits for the next scene");
			MultiplayerState.PendingNotice = message;
			return;
		}
		NotifyStatic(message);
	}

	// taintedWorld — разбор хостинга при смене ИСПОРЧЕННОГО мира (MpTaint): чекпоинт,
	// resume-слот и SessionClosing пропускаются (мир невалиден, клиенты уже выкинуты
	// Tainted-broadcast'ом в MpTaint.Begin), но остановка _saveSync/Net и сброс
	// статических реестров обязательны — BeginHosting чистит только PlayerRegistry,
	// и без этого дедуп-наборы/PendingCommands/LastTouchedByWorldSeq переживали
	// смену мира и подтекали в новую сессию (026-F2)
	// true — чекпоинт партии записан; false — хостинг закрыт без сохранения
	// (taintedWorld, RollbackPending или сбой записи). Вызывающие без нужды в ответе
	// игнорируют его, а выход хоста по нему решает, пускать ли приложение на выход.
	public static bool EndHosting(bool taintedWorld = false, bool worldSwitch = false, bool skipCheckpoint = false)
	{
		if (SessionController.Role != SessionRole.Host)
		{
			return false;
		}
		if (!taintedWorld)
		{
			PersistResumeSlot();
		}
		SessionController.Transition(SessionRole.Host, SessionState.HostClosing, taintedWorld ? "tainted world switch" : "by request");
		// Чекпоинт при выходе — только из целого мира. Испорченный (taintedWorld) не сохраняется
		// вовсе; мир, оставшийся наполовину преобразованным после отката смены режима (из него
		// идёт или не состоялась перезагрузка из чекпоинта), чекпоинт перезаписал бы в слот
		// партии поверх оригинала
		// skipCheckpoint — хост уже записал финальный сейв перед выходом (CloseHostBeforeQuit)
		// или явно выбрал «Выйти без сохранения»: не пишем слот второй раз.
		bool checkpointAllowed = !skipCheckpoint && !taintedWorld && !ModeMigration.RollbackPending;
		bool checkpointSaved = false;
		if (!taintedWorld)
		{
			if (checkpointAllowed)
			{
				try
				{
					// сбой записи сейва прежде не доходил до хоста: следующий запуск
					// начинался с предыдущего сохранения, хотя хост уверен, что всё записано
					checkpointSaved = _saveSync?.SaveWorldForClient() == true;
					if (!checkpointSaved)
					{
						ReportCheckpointFailed(worldSwitch);
					}
				}
				catch (Exception ex)
				{
					MpLog.Error($"EndHosting checkpoint failed: {ex.Message}");
					checkpointSaved = false;
					ReportCheckpointFailed(worldSwitch);
				}
			}
			try
			{
				if (Net != null && Net.IsActive && Net.HasAudience())
				{
					// остановка сессии идёт следующими строками: обычная рассылка не успевала
					// дойти до транспорта, и гости видели обрыв связи вместо закрытия сессии
					Net.BroadcastBeforeStop(MpJson.Serialize(new NetMessage
					{
						Type = MsgType.SessionClosing,
						Reason = "host_close"
					}));
				}
			}
			catch (Exception notifyError)
			{
				MpLog.Error($"EndHosting notify failed: {notifyError.Message}");
			}
		}
		try
		{
			_saveSync?.Stop();
		}
		catch (Exception saveSyncStopError)
		{
			MpLog.Dbg($"ModEntry.EndHosting: _saveSync.Stop failed: {saveSyncStopError.Message}");
		}
		try
		{
			Net?.Stop();
		}
		catch (Exception networkStopError)
		{
			MpLog.Dbg($"ModEntry.EndHosting: Net.Stop failed: {networkStopError.Message}");
		}
		ForgetClosedSessionPeers();
		try
		{
			// активный эпизод отключения не переживает конец хостинга: его тик зовётся только
			// из host-ветки OnUpdate (после Transition(Off) кадр туда не доходит), а поля
			// эпизода — instance-поля, ResetStaticSessionState их не трогает. Без снятия
			// ForcedPause ожидания, кнопка «продолжить без игрока» и список ушедших
			// протекали в соло и следующую партию (диалоги с именами прошлой сессии).
			// Гвард обязателен: без эпизода ReleaseDisconnectPause снял бы собственную
			// паузу хоста (_wasPausedBeforeDisconnect по умолчанию false)
			if (_instance != null && _instance._disconnectPause.IsActive)
			{
				_instance._disconnectPause.ReleaseDisconnectPause();
			}
		}
		catch (Exception disconnectEpisodeError)
		{
			MpLog.Dbg($"ModEntry.EndHosting: ReleaseDisconnectPause failed: {disconnectEpisodeError.Message}");
		}
		try
		{
			// W-01: false = тот же мир (stop-sharing/rehost): нельзя сбрасывать
			// монотонные PlayerId/WorldSeq, иначе EconomyRouter.RecentIds даёт
			// повтор event-id. worldSwitch:true — полный сброс нового мира.
			ResetStaticSessionState(preserveWorldIdentity: !worldSwitch);
		}
		catch (Exception sessionError)
		{
			MpLog.Dbg($"ModEntry.EndHosting: ResetStaticSessionState failed: {sessionError.Message}");
		}
		try
		{
			// ростер принадлежит партии, а не процессу: Clear звался только из
			// BeginHosting/LeaveSession/HandleHostDisconnected, и после EndHosting хост
			// оставался в том же мире со списком прошлой сессии — PlayersWindow, бейджи
			// авторов и диагностика показывали уже отключённых игроков до следующего
			// BeginHosting
			PlayerRegistry.Clear();
		}
		catch (Exception rosterCleanupError)
		{
			MpLog.Dbg($"ModEntry.EndHosting: PlayerRegistry.Clear failed: {rosterCleanupError.Message}");
		}
		try
		{
			// история чата и хостовый рейт-лимитер переживали EndHosting (Clear звался
			// только из LeaveSession/HandleHostDisconnected): при повторном хостинге того
			// же процесса ChatWindow показывал строки прошлой сессии, включая
			// Rejected-остатки; _hostRateByPlayer тоже привязан к партии, а не к процессу
			ChatLog.Clear();
		}
		catch (Exception chatCleanupError)
		{
			MpLog.Dbg($"ModEntry.EndHosting: ChatLog.Clear failed: {chatCleanupError.Message}");
		}
		try
		{
			// хост остаётся в том же мире: оверлеи чужих курсоров больше некому тикать
			// (в Solo кадровый Update не доходит до TickRemote) — сносим явно, иначе
			// замершие курсоры рисуются в одиночной игре бессрочно
			_instance?._cursorSync.ClearRemoteCursors();
		}
		catch (Exception cursorCleanupError)
		{
			MpLog.Dbg($"ModEntry.EndHosting: ClearRemoteCursors failed: {cursorCleanupError.Message}");
		}
		Net = new NetSession();
		try
		{
			MainMenuEntry.Discovery?.Stop();
			MainMenuEntry.Discovery = new AutoDiscovery(MpSettings.DisplayName, 0);
			MainMenuEntry.Discovery.Start(announce: false);
		}
		catch (Exception discoveryRestartError)
		{
			MpLog.Dbg($"ModEntry.EndHosting failed: {discoveryRestartError.Message}");
		}
		SessionController.Transition(SessionRole.Off, SessionState.Solo, taintedWorld ? "tainted world switch" : "host closed");
		// taint-путь уже объяснён уведомлением MpTaint.Begin — «host closed» там был бы шумом
		if (!taintedWorld)
		{
			if (worldSwitch)
			{
				// Мир выгружается синхронно: тост в NotificationManager уже уничтоженной
				// сцены не виден. Показываем сообщение в следующей сцене, но не затираем
				// им уже поставленный более важный отказ чекпоинта/смены режима.
				if (string.IsNullOrEmpty(MultiplayerState.PendingNotice))
				{
					MultiplayerState.PendingNotice = MpStrings.Get("mp_host_closed_left");
				}
			}
			else
			{
				NotifyStatic(MpStrings.Get("mp_host_closed"));
			}
		}
		return checkpointSaved;
	}

	private static void LoadHostPartyRules()
	{
		// мета, права по умолчанию и своя запись в ростере — тот же загрузчик, что и на
		// старте мира хоста (LoadPartyRulesOnWorldStart): блок дословно дублировался здесь,
		// и каждое расширение списка прав (электрификация, финансы) правилось в двух местах
		LoadPartyRulesOnWorldStart();
		// host-only персистентность ниже — только при привязке меты к слоту сейва: без файла
		// Current*-снимки ещё содержали бы прошлый мир процесса. Каскад тот же, что внутри
		// загрузчика (обоснование «слот — первый источник» — там): MetaSaveFilename читает
		// те же чистые геттеры в тот же момент и даёт то же имя слота
		string saveFilename = Permissions.MetaSaveFilename;
		if (!string.IsNullOrEmpty(saveFilename))
		{
			try
			{
				var authorshipEntries = MpMeta.CurrentAuthorship?.Entries;
				var authorRecords = new List<AuthorshipRegistry.AuthorRecord>();
				if (authorshipEntries != null)
				{
					foreach (var authorship in authorshipEntries)
					{
						if (authorship != null && !string.IsNullOrEmpty(authorship.ObjectKey))
						{
							authorRecords.Add(new AuthorshipRegistry.AuthorRecord
							{
								ObjectKey = authorship.ObjectKey,
								AuthorGuid = authorship.AuthorGuid ?? "",
								AtUtcTicks = authorship.AtUtcTicks
							});
						}
					}
				}
				AuthorshipRegistry.LoadFrom(authorRecords);
				if (authorRecords.Count > 0)
				{
					MpLog.Info($"AUTHORSHIP: {authorRecords.Count} записей загружено из меты мира");
				}
				// старый мир без записей авторства: владелец компании — автор её
				// существующих построек и машин (бейдж «кто построил» не должен
				// молча писать «Автор не записан» на станции/депо из сейва)
				AuthorshipBackfill.Run();
				// персистентные привязки steamId→guid (схема 3): без них первый входящий
				// после рестарта успевал заявить GUID жертвы своим — закрепление
				// SteamIdentityRegistry жило только в памяти процесса
				try
				{
					SteamIdentityRegistry.LoadPersisted(MpMeta.CurrentIdentities?.Entries);
				}
				catch (Exception identityError)
				{
					MpLog.Dbg($"ModEntry.LoadHostPartyRules identities: {identityError.Message}");
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"ModEntry.LoadHostPartyRules failed: {ex.Message}");
			}
			// roadmap-персистентность: хвост летописи (идемпотентно по EventId) и
			// per-company политика автозамены
			try
			{
				var chronicleTail = MpMeta.CurrentChronicleEvents;
				if (chronicleTail != null)
				{
					for (int c = 0; c < chronicleTail.Count; c++)
					{
						Chronicle.Apply(chronicleTail[c]);
					}
					if (chronicleTail.Count > 0)
					{
						MpLog.Info($"CHRONICLE: {chronicleTail.Count} событий восстановлено из меты");
					}
				}
			}
			catch (Exception exChron)
			{
				MpLog.Dbg($"Chronicle meta restore: {exChron.Message}");
			}
			try
			{
				ReplacementPolicy.LoadFromJson(MpMeta.CurrentReplacementPoliciesJson);
			}
			catch (Exception exRepl)
			{
				MpLog.Dbg($"ReplacementPolicy meta restore: {exRepl.Message}");
			}
		}
	}

	// Всем: права, правила партии, список игроков (каждому — с его собственным PlayerId), время.
	private void BroadcastPartyState()
	{
		Net.Broadcast(MpJson.Serialize(Permissions.ToMessage()));
		Net.Broadcast(MpJson.Serialize(MpMeta.ToMessage()));
		foreach (int peerKey in PlayerRegistry.PeerKeys())
		{
			// per-peer: настоящий GUID личности в ростере виден только владельцу записи
			var partyState = PlayerRegistry.HostToMessage(peerKey);
			try
			{
				_cursorSync.AppendPlayerAttempts(partyState);
			}
			catch (Exception attemptsError)
			{
				MpLog.Dbg($"ModEntry.OnClientReady: AppendPlayerAttempts failed: {attemptsError.Message}");
			}
			partyState.PlayerId = PlayerRegistry.PlayerIdOfPeer(peerKey);
			NetSession.SendToPeerKey(peerKey, MpJson.Serialize(partyState));
		}
		BroadcastTimeSyncIfHost(forceClock: true);
	}

	public static void OnJoinPeerDisconnected(int peerKey = 0)
	{
		// до ForgetPeer ниже: потом SteamId этого пира уже не узнать
		string disconnectKey = DisconnectPause.IdentityKeyOf(peerKey);
		SaveRequests.ForgetPeer(peerKey);
		_saveSync?.ForgetJoiner(peerKey);
		try
		{
			RemovalPlanStore.RemoveForPeer(peerKey);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ModEntry.OnJoinPeerDisconnected: RemovalPlanStore.RemoveForPeer failed: {ex.Message}");
		}
		// буфер гейта входа пира не должен переживать его дисконнект (L-135):
		// оставшаяся запись держала чужие кадры до конца сессии
		JoinGateBuffer.Drop(peerKey);
		try
		{
			SteamAuth.OnPeerDisconnected(peerKey);
			SteamIdentityRegistry.ForgetPeer(peerKey);
			SessionWhitelist.ForgetPeer(peerKey);
		}
		catch (Exception authCleanupError)
		{
			MpLog.Dbg($"ModEntry.OnJoinPeerDisconnected failed: {authCleanupError.Message}");
		}
		try
		{
			var instance = _instance;
			if (instance == null)
			{
				return;
			}
			var peer = HostPeerRegistry.Find(peerKey);
			bool wasReady = peer != null && peer.Phase == HostPeerPhase.Ready;
			bool intentionalLeave = HostPeerRegistry.ConsumeIntentional(peerKey) || peer != null && peer.IntentionalLeave;
			string playerName = (peer != null && !string.IsNullOrEmpty(peer.PlayerName)) ? peer.PlayerName : "?";
			bool hostingActive = Net != null && Net.IsActive && Net.IsHost && SessionController.State == SessionState.Hosting;
			bool shouldRecover = wasReady && !intentionalLeave && hostingActive;
			if (shouldRecover)
			{
				PlayerRegistry.HostSetState(peerKey, PlayerRegistry.PlayerState.Recovering);
				HostPeerRegistry.KeepForRecovery(peerKey, 120000, disconnectKey);
			}
			else
			{
				PlayerRegistry.HostRemovePeer(peerKey);
				ForgetOperationStream(peerKey);
			}
			if (JoinPause.CloseJoinAttempt(peerKey, success: false, shouldRecover))
			{
				instance._joinPause.ReleaseJoinPause();
			}
			if (wasReady && hostingActive)
			{
				if (intentionalLeave)
				{
					instance._disconnectPause.PromptContinueWithoutPlayer(playerName, immediate: true);
				}
				else
				{
					instance._disconnectPause.StartDisconnectEpisode(playerName, disconnectKey);
				}
			}
		}
		catch (Exception disconnectError)
		{
			MpLog.Error($"OnJoinPeerDisconnected failed: {disconnectError.Message}");
		}
	}

	// Гонка намеренного выхода: OnJoinPeerDisconnected успел начать эпизод ожидания,
	// а PlayerLeaving пришёл только следующим кадром (main-thread actions дренируются
	// раньше Inbox). Переводим пира из Recovering в обычный намеренный выход, чтобы
	// мир не стоял на паузе 120 секунд ради игрока, который уже ушёл.
	private void ResolveLateIntentionalLeave(int peerKey, string recoveryKey, string playerName)
	{
		try
		{
			HostPeerRegistry.Remove(peerKey);
			PlayerRegistry.HostRemovePeer(peerKey);
			ForgetOperationStream(peerKey);
			_disconnectPause.StopWaitingFor(recoveryKey);
			MpLog.Info($"DISCONNECT-EPISODE: late PlayerLeaving for peer {peerKey} reclassified as intentional leave");
			_disconnectPause.PromptContinueWithoutPlayer(playerName, immediate: true);
		}
		catch (Exception ex)
		{
			MpLog.Error($"ResolveLateIntentionalLeave failed: {ex.Message}");
		}
	}

	// 13 МБ по relay + загрузка мира на слабом ПК — в логе 29.09 вышло ~5 мин
	// Поток операций ушедшего пира больше не нужен: новый JoinNonce создаёт новый
	// StreamRec, а старый со своим Dictionary<long, OpRec> жил до конца сессии —
	// эвикция в OperationStreams.Complete для него больше не запускается (срабатывает
	// только при Ops.Count > 1024). Пиры в окне восстановления поток сохраняют:
	// вернувшийся продолжает ту же нумерацию операций.
	internal static void ForgetOperationStream(int peerKey)
	{
		int droppedOps = OperationStreams.ForgetPeer(peerKey);
		if (droppedOps > 0)
		{
			MpLog.Info($"OPSTREAM forget peer {peerKey}: {droppedOps} записей потока снято");
		}
	}

	private const float JoinSilenceLimitSeconds = 900f;

	// Соединение без Hello — ещё не игрок, а вход, который может ждать медленный Steam-билет.
	// Обычный 30-с таймаут живости обрывал бы его раньше, чем билет успеет прийти.
	private const float UnadmittedSilenceLimitSeconds = 120f;

	private static void CheckPeerLiveness()
	{
		try
		{
			float now = Time.unscaledTime;
			if (now < _nextLivenessCheckAt)
			{
				return;
			}
			_nextLivenessCheckAt = now + 5f;
			var deadPeers = NetSession.DeadPeersNow();
			if (deadPeers == null || deadPeers.Count == 0)
			{
				return;
			}
			foreach (int peerKey in deadPeers)
			{
				float idleSeconds = NetSession.PeerIdleSeconds(peerKey);
				if (Net.IsHost)
				{
					var peer = HostPeerRegistry.Find(peerKey);
					// гость у двери молчит законно: ждёт ответа хоста или очереди, свой предел у JoinDoor
					if (peer == null && (idleSeconds < UnadmittedSilenceLimitSeconds
						|| _saveSync?.IsWaitingAtDoor(peerKey) == true))
					{
						continue;
					}
					// потолок ожидания загрузки: раньше «keeping» бесконечно — зависший (но не
					// разорвавший соединение) клиент навсегда держал окно входа и бэклог сообщений
					if (peer != null
						&& (peer.Phase == HostPeerPhase.Transferring || peer.Phase == HostPeerPhase.WaitingReady)
						&& idleSeconds < JoinSilenceLimitSeconds)
					{
						MpLog.Info($"LIVENESS: peer {peerKey} silent {idleSeconds:F0}s during save transfer — keeping");
					}
					else
					{
						MpLog.Info($"LIVENESS: peer {peerKey} silent for {idleSeconds:F0}s — disconnecting");
						NetSession.DisconnectPeer(peerKey, $"liveness timeout {idleSeconds:F0}s");
					}
				}
				else if (peerKey == 0)
				{
					// тишина хоста — потеря связи, а НЕ «хост закрыл сессию»: реакция едина с
					// 20-с сторожем ClientLinkLost (ModEntry.Update — пауза + окно реконнекта
					// на 120с). Прежний прямой HandleHostDisconnected("mp_host_closed_session")
					// врал причиной и на 10-й секунде убивал уже открытое окно реконнекта
					MpLog.Info($"LIVENESS: host silent for {idleSeconds:F0}s — treating as lost");
					// флаг нужен, только если 20-с сторож ещё не взял управление: при живом
					// окне реконнекта он дал бы лишь повторный тост «связь потеряна»
					if (_instance?._reconnect.IsActive != true)
					{
						Net.FlagHostDisconnected();
					}
					NetSession.DisconnectPeer(peerKey, "liveness timeout");
				}
				else
				{
					MpLog.Info($"LIVENESS: peer {peerKey} silent for {idleSeconds:F0}s");
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"CheckPeerLiveness failed: {ex.Message}");
		}
	}

	public static void ContinueWithoutDisconnectedPlayer()
	{
		_instance?._disconnectPause.ContinueWithoutPlayer();
	}

	public static void OnClientJoinStarted()
	{
		SignalSync.NotePeerJoined();
		MultiplayerState.RunOnMainThread(() =>
		{
			_instance?._joinPause.JoinLockCore();
		});
	}

}
