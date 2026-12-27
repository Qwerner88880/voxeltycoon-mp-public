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

// Хост-сессия: старт/стоп хостинга, сейвы по запросу, join-gate (OnClientReady), liveness, replay-флаш, эпизоды отключения.
public partial class ModEntry
{
	private bool _pausedForDisconnect;

	private bool _wasPausedBeforeDisconnect;

	private bool _applyingDisconnectPause;

	private float _disconnectDeadlineAt;

	private bool _disconnectDialogShown;

	private string _disconnectEpisodeName = "";

	// кого ждём после обрыва связи. Раньше ждали одного: при 3+ игроках вернувшийся (или вошедший новый) игрок
	// снимал паузу и писал «вернулся» за другого, хотя второй отвалившийся ещё не вернулся
	// ключ — личность игрока (SteamId/guid), значение — имя для сообщений: по одному имени два игрока
	// с одинаковым ником сливались в одну запись
	private readonly Dictionary<string, string> _disconnectWaiting = new(StringComparer.Ordinal);

	private bool _wasPausedBeforeJoinLock;

	private static float _lastReplayFlushAt;

	// как часто хост дочищает очереди повтора готовых пиров
	// 15.10: бэклог роста городов (тысячи CityBuilding) отдавался по 80 за 0,5 с = 160/с и разгребался ~1,5 минуты;
	// всё это время подтверждения действий гостя стояли в той же очереди, и он кликал по 24 раза.
	// Теперь 120 за 0,25 с = 480/с (клиент применяет здание города за ~2 мс — нагрузка на кадр остаётся ниже ~1 с/с)
	private const float ReplayFlushIntervalSeconds = 0.25f;

	private const int ReplayFlushBatch = 120;

	private static float _nextLivenessCheckAt;

	// шаг 5 защиты: срок действия релизной копии (tools/release/stamp_expiry.ps1); пустой слот = без срока
	private static bool RefuseIfReleaseExpired()
	{
		if (!ReleaseExpiry.IsExpired)
		{
			return false;
		}
		MpLog.Error($"Release expired ({ReleaseExpiry.ExpiresOnUtc:yyyy-MM-dd} UTC) — multiplayer refuses to start");
		NotifyStatic(MpStrings.Get("mp_release_expired"));
		return true;
	}

	// anti-tamper: хэш своего файла не совпал с ожидаемым (tools/release/stamp_antitamper.ps1) —
	// кто-то изменил DLL после релиза (например, вырезал одну из этих же проверок патчем байт)
	private static bool RefuseIfTampered()
	{
		if (!AntiTamper.IsTampered)
		{
			return false;
		}
		MpLog.Error("Release file hash mismatch (anti-tamper) — multiplayer refuses to start");
		NotifyStatic(MpStrings.Get("mp_release_tampered"));
		return true;
	}

	// общий гейт всех точек входа в мультиплеер (хост/клиент/реконнект)
	internal static bool RefuseIfReleaseBlocked()
	{
		return RefuseIfReleaseExpired() || RefuseIfTampered();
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
			if (_instance != null && _instance._pausedForDisconnect)
			{
				_instance.ReleaseDisconnectPause();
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
					MultiplayerState.PendingNotice = MpStrings.Get("mp_host_closed");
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

	private readonly Dictionary<int, Queue<bool>> _saveRequestQueue = new();

	private readonly Dictionary<int, bool> _saveDialogFreshCopy = new();

	private static void HandleClientSaveRequest(NetMessage msg, int senderPeerKey)
	{
		ModEntry instance = _instance;
		if (instance == null)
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
			if (!instance._saveRequestQueue.TryGetValue(senderPeerKey, out queue))
			{
				queue = new Queue<bool>();
				instance._saveRequestQueue[senderPeerKey] = queue;
			}
			bool current;
			if ((instance._saveDialogFreshCopy.TryGetValue(senderPeerKey, out current) && current == msg.SaveFreshCopy)
				|| queue.Contains(msg.SaveFreshCopy))
			{
				DeclineClientSaveRequest(msg, senderPeerKey, SaveSync.HostBusyReason);
				return;
			}
			queue.Enqueue(msg.SaveFreshCopy);
			MpLog.Info($"SaveRequest: queued {(msg.SaveFreshCopy ? "copy" : "save")} for peer {senderPeerKey} behind the open dialog");
			return;
		}
		ShowSaveRequestDialog(instance, msg, senderPeerKey);
	}

	private static void ShowSaveRequestDialog(ModEntry instance, NetMessage msg, int senderPeerKey)
	{
		// Резервируем пира ДО RunOnMainThread: если save и copy пришли в одном
		// дренаже Inbox, иначе оба увидели бы пустой _saveDialogOpenFor и открыли
		// два диалога поверх друг друга вместо очереди.
		_saveDialogOpenFor.Add(senderPeerKey);
		instance._saveDialogFreshCopy[senderPeerKey] = msg.SaveFreshCopy;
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
						instance._saveDialogFreshCopy.Remove(senderPeerKey);
						// Закрытие по Esc/оверлею — тоже отказ: клиент не должен молча
						// ждать ответа, а его копийный таймаут так и не стартовал бы.
						if (!answered)
						{
							DeclineClientSaveRequest(msg, senderPeerKey, SaveSync.HostDeclinedReason);
						}
						instance.ShowNextQueuedSaveRequest(senderPeerKey);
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
					instance._saveDialogFreshCopy.Remove(senderPeerKey);
					MpLog.Error($"Save request dialog failed: {dialogError.Message}");
					DeclineClientSaveRequest(msg, senderPeerKey, SaveSync.HostBusyReason);
					instance.DeclineQueuedSaveRequests(senderPeerKey);
				}
			});
		}
		catch (Exception requestError)
		{
			_saveDialogOpenFor.Remove(senderPeerKey);
			instance._saveDialogFreshCopy.Remove(senderPeerKey);
			MpLog.Error($"HandleClientSaveRequest failed: {requestError.Message}");
			DeclineClientSaveRequest(msg, senderPeerKey, SaveSync.HostBusyReason);
			instance.DeclineQueuedSaveRequests(senderPeerKey);
		}
	}

	private void DeclineQueuedSaveRequests(int senderPeerKey)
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

	private void ShowNextQueuedSaveRequest(int senderPeerKey)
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
		ShowSaveRequestDialog(this, new NetMessage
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

	// Хост: клиент загрузил мир. Отдать ему придержанные на время входа сообщения, снять паузы,
	// затем довести его мир до текущего состояния (летопись, производство, конвейеры, машины,
	// маршруты) и разослать всем права, правила и список игроков.
	private void OnClientReady(int peerKey = 0)
	{
		try
		{
			MpLog.Info("Client ready: sending full state resync");
			if (HostPeerRegistry.MarkReady(peerKey, out var _))
			{
				DeliverHeldMessages(peerKey);
			}
			if (!HostPeerRegistry.AnyLoading() && !HostPeerRegistry.AnyReplayRemaining())
			{
				// окно гасится только при ПУСТЫХ бэклогах:
				// раньше хвост >80 дренировался по 0.5с уже «вне окна» — свежие
				// кадры обгоняли старшие, StaleGuard резал дельты
				MultiplayerState.JoinReplay = false;
				ResumeIfPausedForJoin();
			}
			if (_pausedForDisconnect)
			{
				string returnedKey = IdentityKeyOf(peerKey);
				if (_disconnectWaiting.TryGetValue(returnedKey, out var returnedName))
				{
					_disconnectWaiting.Remove(returnedKey);
					NotifyStatic(MpStrings.Get("mp_dc_returned", returnedName));
				}
				if (_disconnectWaiting.Count == 0)
				{
					ReleaseDisconnectPause();
				}
				else
				{
					_disconnectEpisodeName = string.Join(", ", _disconnectWaiting.Values);
				}
			}
			ResearchSync.SendCompanyResearchSync();
			// peerKey 0 (старт мира при подключённой аудитории) — «всем готовым»:
			// адресные SendFull с литеральным 0 дропаются в Send.cs как unknown peer 0,
			// поэтому 0 разворачиваем в ключи готовых пиров — иначе полресинка тихий no-op
			if (peerKey != 0)
			{
				SendPostReadyState(peerKey);
			}
			else
			{
				List<int> readyPeerKeys = HostPeerRegistry.AllPeerKeys();
				for (int readyIndex = 0; readyIndex < readyPeerKeys.Count; readyIndex++)
				{
					if (HostPeerRegistry.Find(readyPeerKeys[readyIndex])?.Phase == HostPeerPhase.Ready)
					{
						SendPostReadyState(readyPeerKeys[readyIndex]);
					}
				}
			}
			WireSync.SendAll(Net);
			if (CloseJoinAttempt(peerKey, success: true))
			{
				ResumeIfPausedForJoin();
			}
			ResyncWorldFor(peerKey);
			BroadcastPartyState();
		}
		catch (Exception readyError)
		{
			MpLog.Error($"OnClientReady failed: {readyError}");
		}
	}

	// адресная часть пост-готовности одному пиру: авторство, контракты, моды, мировой бит, летопись, история действий стенда
	private void SendPostReadyState(int peerKey)
	{
		AuthorshipSync.SendFull(peerKey);
		ContractSync.SendFull(peerKey);
		ModStateSync.SendFull(peerKey);
		ModFieldSync.SendFull(peerKey);
		SendReplacementPolicies(peerKey);
		SendWorldBeatTo(peerKey);
		SendChronicleSnapshot(peerKey);
		SendLiveTestHistory(peerKey);
	}

	// Стенд прогона: вошедшему в готовность гостю — вся прежняя история LIVETEST-ACTION хоста
	// (кусок общего лога с меткой LiveTest.HistoryLabel). Общий лог уходит только тем, кто слушал
	// в тот момент, и поздно вошедший гость иначе не получает ни целей ранних построек хоста, ни
	// снимков их доставки. Вне стенда метод ничего не делает.
	private void SendLiveTestHistory(int peerKey)
	{
		if (!LiveTest.Active || !LiveTest.IsHost || _liveTestScript == null)
		{
			return;
		}
		string history = _liveTestScript.OwnActionHistory();
		if (string.IsNullOrEmpty(history))
		{
			return;
		}
		MpLog.Info($"LIVETEST: history of own actions sent to peer {peerKey} ({history.Length} chars)");
		NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
		{
			Type = MsgType.LogShare,
			LogText = history,
			LogFrom = LiveTest.HistoryLabel
		}));
	}

	// per-company пороги автозамены: перезашедший клиент получает свою политику сразу,
	// а не после первого собственного интента — до этого значок/цены считались по
	// глобальным порогам; MinValue = «не задано» (тем же маркером пользуется интент)
	private static void SendReplacementPolicies(int peerKey)
	{
		try
		{
			foreach (var policy in ReplacementPolicy.Policies())
			{
				if (float.IsNaN(policy.WearThreshold) && float.IsNaN(policy.MoneyMultiplier))
				{
					continue;
				}
				NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
				{
					Type = MsgType.ReplacementSettingsSync,
					CompanyGuid = policy.CompanyGuid,
					ReplacementMoneyThreshold = float.IsNaN(policy.MoneyMultiplier) ? float.MinValue : policy.MoneyMultiplier,
					ReplacementWearThreshold = float.IsNaN(policy.WearThreshold) ? float.MinValue : policy.WearThreshold,
					ReplacementWearToggled = policy.WearToggled
				}));
			}
		}
		catch (Exception replacementError)
		{
			MpLog.Dbg($"SendPostReadyState replacement policies failed: {replacementError.Message}");
		}
	}

	// Команды, придержанные воротами входа, возвращаются в конвейер; сообщения, копившиеся
	// для пира, пока он грузил мир, уходят ему в исходном порядке.
	private void DeliverHeldMessages(int peerKey)
	{
		FlushJoinGateBuffer(peerKey);
		// стартовый снимок конвейеров НЕ здесь: OnClientReady сразу после этого зовёт
		// ResyncWorldFor, который и отправляет его — дубль удваивал джойн-трафик
		// (полный перебор CollectAllCargoes батчами по 128 на каждом входе)
		// DIRECT, не SendToPeerKey: обычный путь перепарковывал извлечённое
		// обратно в replay при непустом остатке — партия вращалась вхолостую
		// и переставляла блоки
		// maxPerFlush не задаём — первая партия дефолтных 80, хвост до-дренируется
		// ContinueReplayFlush порциями ReplayFlushBatch под ещё открытым окном
		// JoinReplay (оно гасится только по пустым бэклогам — см. OnClientReady)
		int replayedCount = HostPeerRegistry.FlushReplay(peerKey, (json, key) =>
		{
			NetSession.SendToPeerKeyDirect(key, json);
		});
		if (replayedCount > 0)
		{
			MpLog.Info($"JoinReplay: delivered {replayedCount} held messages to peer {peerKey}");
		}
	}

	private static void SendChronicleSnapshot(int peerKey)
	{
		try
		{
			var chronicleEvents = Chronicle.SnapshotJsonAfter(0L);
			if (chronicleEvents.Count > 0)
			{
				NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
				{
					Type = MsgType.ChronicleSnapshot,
					Reason = JsonConvert.SerializeObject(chronicleEvents.ToArray())
				}));
			}
		}
		catch (Exception chronicleError)
		{
			MpLog.Dbg($"OnClientReady Chronicle snapshot failed: {chronicleError.Message}");
		}
	}

	// Ресинк мира при входе: адресно вошедшему пиру уходят производство,
	// конвейеры и версии объектов (peerKey 0 — всем). Машины, маршруты и
	// лаборатории — net.Broadcast внутри SendFullVehicleState/SendAllRoutes/
	// SendAllLabResearch (per-peer отправок для них нет): каждый вход/реконнект
	// по-прежнему грузит ВСЕХ клиентов полным флотом, всеми маршрутами и
	// лабораториями — объём пропорционален размеру мира на каждого игрока.
	private void ResyncWorldFor(int peerKey)
	{
		if (peerKey != 0)
		{
			try
			{
				_productionSync.ForceFullSnapshotForPeer(peerKey);
			}
			catch (Exception exPeerResync)
			{
				MpLog.Dbg($"OnClientReady peer resync: {exPeerResync.Message}");
			}
		}
		else
		{
			_productionSync.ForceFullSnapshot();
		}
		TaskStateSync.OnClientReady();
		CommandPipeline.SendVersionSync(Net, peerKey, null);
		if (peerKey != 0)
		{
			_conveyorSync.SendInitialToPeer(Net, peerKey);
		}
		else
		{
			_conveyorSync.FullResync(Net);
		}
		if (Company.Current != null)
		{
			var vehicles = VehicleSync.AllVehicles();
			for (int vehicleIndex = 0; vehicleIndex < vehicles.Count; vehicleIndex++)
			{
				var vehicle = vehicles[vehicleIndex];
				try
				{
					VehicleSync.SendFullVehicleState(vehicle);
				}
				catch (Exception vehicleResyncError)
				{
					MpLog.Error($"OnClientReady vehicle resync failed: {vehicleResyncError.Message}");
				}
			}
		}
		RouteSync.SendAllRoutes(Net);
		EconomyIntents.SendAllLabResearch();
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
				AppendPlayerAttempts(partyState);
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

	private static readonly Dictionary<ulong, float> _joinRequestShownAt = new();

	/// <summary>Хост: незнакомый Steam-аккаунт пытался войти при включённом списке доверенных.
	/// Показываем запрос; «Разрешить» добавляет игрока в общий список (во всех мирах хоста), и игрок,
	/// ждущий у двери, входит сам (SaveSync.TickDoor).</summary>
	public static void ShowJoinRequest(ulong steamId, string playerName, string releaseWatermark = null)
	{
		try
		{
			if (Net == null || !Net.IsActive || !Net.IsHost)
			{
				MpLog.Info("JOIN-REQUEST skipped: сеть не хостовая (" + steamId + ")");
				return;
			}
			if (SessionWhitelist.Contains(steamId))
			{
				MpLog.Info("JOIN-REQUEST skipped: " + steamId + " уже в списке доверенных");
				return;
			}
			float now = Time.unscaledTime;
			// ждущему у двери запрос показывается всегда: закрытое уведомление иначе оставляло бы его
			// ждать ответа, которого хост уже не может дать
			bool waiting = _saveSync?.IsWaitingAtDoor(steamId) == true;
			if (!waiting && _joinRequestShownAt.TryGetValue(steamId, out float shownAt) && now - shownAt < 60f)
			{
				MpLog.Info("JOIN-REQUEST skipped: повтор " + steamId + " в пределах 60 с");
				return;
			}
			_joinRequestShownAt[steamId] = now;
			string display = string.IsNullOrEmpty(playerName) ? steamId.ToString() : playerName;
			Action allow = () =>
			{
				string saveFilename = MpWorldSave.CurrentSlotFilename ?? MultiplayerState.LastVerifiedSave
					?? MultiplayerState.SelectedSaveFilename;
				bool added = SessionWhitelist.Add(steamId, playerName ?? "", saveFilename, out string addError);
				MpLog.Info("JOIN-REQUEST allow " + steamId + ": " + (added ? "добавлен" : "ошибка " + addError));
				if (added)
				{
					ShowNotification(MpStrings.Get(
						_saveSync?.IsWaitingAtDoor(steamId) == true ? "mp_wl_allowed_entering" : "mp_wl_allowed", display));
				}
				else
				{
					ShowNotification(MpStrings.Get("mp_wl_add_failed"));
				}
			};
			Action deny = () =>
			{
				MpLog.Info("JOIN-REQUEST deny " + steamId);
				_saveSync?.DeclineJoinRequest(steamId);
			};
			MpCornerNotifications.ShowJoinRequest(steamId, playerName, releaseWatermark, allow, deny);
			MpLog.Info("JOIN-REQUEST shown for " + steamId + " ('" + display + "')");
		}
		catch (Exception ex)
		{
			MpLog.Swallowed("ModEntry.ShowJoinRequest", ex);
		}
	}

	public static void OnJoinPeerDisconnected(int peerKey = 0)
	{
		// до ForgetPeer ниже: потом SteamId этого пира уже не узнать
		string disconnectKey = IdentityKeyOf(peerKey);
		_instance?._saveRequestQueue.Remove(peerKey);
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
		_joinGateBuffer.Remove(peerKey);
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
			if (CloseJoinAttempt(peerKey, success: false, shouldRecover))
			{
				instance.ReleaseJoinPause();
			}
			if (wasReady && hostingActive)
			{
				if (intentionalLeave)
				{
					instance.PromptContinueWithoutPlayer(playerName, immediate: true);
				}
				else
				{
					instance.StartDisconnectEpisode(playerName, disconnectKey);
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
			bool removed = _disconnectWaiting.Remove(recoveryKey);
			if (removed && _disconnectWaiting.Count > 0)
			{
				_disconnectEpisodeName = string.Join(", ", _disconnectWaiting.Values);
			}
			else if (removed && _pausedForDisconnect)
			{
				ReleaseDisconnectPause();
			}
			MpLog.Info($"DISCONNECT-EPISODE: late PlayerLeaving for peer {peerKey} reclassified as intentional leave");
			PromptContinueWithoutPlayer(playerName, immediate: true);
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
	private static void ForgetOperationStream(int peerKey)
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

	private static void ContinueReplayFlush()
	{
		try
		{
			float now = Time.unscaledTime;
			if (now - _lastReplayFlushAt < ReplayFlushIntervalSeconds)
			{
				return;
			}
			_lastReplayFlushAt = now;
			foreach (int peerKey in HostPeerRegistry.AllPeerKeys())
			{
				var peer = HostPeerRegistry.Find(peerKey);
				// только Ready: SendToPeerKey возвращает извлечённое обратно в очередь,
				// пока пир не Ready — периодический флеш ротирует очередь и ломает
				// порядок зависимых операций (подключившемуся пиру OnClientReady отдаёт
				// первую партию — до 80, дефолт maxPerFlush, — а весь хвост до-дренируется
				// именно здесь, порциями ReplayFlushBatch)
				if (peer != null && peer.Phase == HostPeerPhase.Ready && HostPeerRegistry.HasReplayRemaining(peerKey))
				{
					// DIRECT — см. OnClientReady: обычная отправка перепарковывает извлечённое
					int replayedCount = HostPeerRegistry.FlushReplay(peerKey, (json, key) =>
					{
						NetSession.SendToPeerKeyDirect(key, json);
					}, ReplayFlushBatch);
					if (replayedCount > 0)
					{
						MpLog.Dbg($"JoinReplay continue: {replayedCount} -> peer {peerKey}");
					}
				}
			}
			// бэклоги опустошены и никто не грузится — окно
			// закрывается здесь, а не «по готовности последнего» (см. OnClientReady)
			if (MultiplayerState.JoinReplay && !HostPeerRegistry.AnyLoading() && !HostPeerRegistry.AnyReplayRemaining())
			{
				MultiplayerState.JoinReplay = false;
				_instance?.ResumeIfPausedForJoin();
				MpLog.Info("JoinReplay: бэклоги опустошены — окно джойна закрыто");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ContinueReplayFlush: {ex.Message}");
		}
	}

	private void SendRouteTombstones()
	{
		try
		{
			if (_knownRouteIds.Count == 0)
			{
				return;
			}
			var routes = LazyManager<VehicleRouteManager>.Current.Routes;
			var liveRouteIds = new HashSet<int>();
			for (int i = 0; i < routes.Count; i++)
			{
				liveRouteIds.Add(routes[i].Id);
			}
			foreach (int knownRouteId in _knownRouteIds)
			{
				if (!liveRouteIds.Contains(knownRouteId))
				{
					RouteSync.SendRouteById(knownRouteId, removed: true);
				}
			}
			_knownRouteIds.IntersectWith(liveRouteIds);
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendRouteTombstones failed: {ex.Message}");
		}
	}

	private void ReleaseJoinPause()
	{
		if (_pausedForJoin && Net != null && Net.IsHost)
		{
			// паузу снимаем, но окно джойна гасим только при
			// пустых бэклогах (иначе обгон хвоста реплея) — доснимет ContinueReplayFlush
			if (!HostPeerRegistry.AnyLoading() && !HostPeerRegistry.AnyReplayRemaining())
			{
				MultiplayerState.JoinReplay = false;
			}
			ResumeIfPausedForJoin();
			MpLog.Info("Join attempt finished — join pause released");
		}
	}

	private void ResumeIfPausedForJoin()
	{
		if (!_pausedForJoin)
		{
			return;
		}
		try
		{
			var timeManager = LazyManager<TimeManager>.Current;
			if (!_wasPausedBeforeJoinLock && !_hostOverrodePause && timeManager.ForcedPause)
			{
				_applyingJoinPause = true;
				try
				{
					timeManager.ForcedPause = false;
				}
				finally
				{
					_applyingJoinPause = false;
				}
			}
			_pausedForJoin = false;
			NotifyStatic(MpStrings.Get("mp_player_loaded_resumed"));
		}
		catch (Exception ex)
		{
			MpLog.Error($"ResumeIfPausedForJoin failed: {ex.Message}");
		}
	}

	/// <summary>Личность игрока для ожидания после обрыва: SteamId, иначе guid, иначе имя.</summary>
	private static string IdentityKeyOf(int peerKey)
	{
		ulong steamId = SteamIdentityRegistry.SteamIdOf(peerKey);
		if (steamId != 0)
		{
			return "s:" + steamId;
		}
		string guid = PlayerRegistry.IdentityGuidOfPeer(peerKey);
		if (!string.IsNullOrEmpty(guid))
		{
			return "g:" + guid;
		}
		return "n:" + (HostPeerRegistry.Find(peerKey)?.PlayerName ?? "");
	}

	private void StartDisconnectEpisode(string playerName, string key)
	{
		playerName ??= "";
		if (_pausedForDisconnect)
		{
			_disconnectWaiting[key] = playerName;
			_disconnectEpisodeName = string.Join(", ", _disconnectWaiting.Values);
			NotifyStatic(MpStrings.Get("mp_dc_paused", playerName));
			MpCornerNotifications.ShowDisconnect(_disconnectEpisodeName,
				() => _disconnectDeadlineAt - Time.realtimeSinceStartup, ContinueWithoutPlayer);
			MpLog.Info($"DISCONNECT-EPISODE: already waiting — also waiting for {playerName}, timer not restarted");
			return;
		}
		_disconnectWaiting.Clear();
		_disconnectWaiting[key] = playerName;
		_pausedForDisconnect = true;
		_disconnectDialogShown = false;
		_disconnectEpisodeName = playerName;
		_disconnectDeadlineAt = Time.realtimeSinceStartup + 120f;
		try
		{
			var timeManager = LazyManager<TimeManager>.Current;
			_wasPausedBeforeDisconnect = timeManager.ForcedPause;
			if (!timeManager.ForcedPause)
			{
				_applyingDisconnectPause = true;
				try
				{
					timeManager.ForcedPause = true;
				}
				finally
				{
					_applyingDisconnectPause = false;
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"Disconnect pause failed: {ex.Message}");
		}
		NotifyStatic(MpStrings.Get("mp_dc_paused", playerName));
		MpCornerNotifications.ShowDisconnect(_disconnectEpisodeName,
			() => _disconnectDeadlineAt - Time.realtimeSinceStartup, ContinueWithoutPlayer);
		MpLog.Info($"DISCONNECT-EPISODE: waiting up to 120s for {playerName}");
	}

	private void CheckDisconnectEpisode()
	{
		if (_pausedForDisconnect && !_disconnectDialogShown && Time.realtimeSinceStartup >= _disconnectDeadlineAt)
		{
			_disconnectDialogShown = true;
			ContinueWithoutPlayer();
		}
	}

	private void PromptContinueWithoutPlayer(string playerName, bool immediate)
	{
		try
		{
			if (immediate)
			{
				MpCornerNotifications.ShowDisconnectedNotice(playerName);
			}
			else
			{
				MpCornerNotifications.ShowDisconnect(playerName,
					() => _disconnectDeadlineAt - Time.realtimeSinceStartup, ContinueWithoutPlayer);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"PromptContinueWithoutPlayer failed: {ex.Message}");
		}
	}

	private void ContinueWithoutPlayer()
	{
		if (_pausedForDisconnect)
		{
			ReleaseDisconnectPause();
			NotifyStatic(MpStrings.Get("mp_dc_continued", _disconnectEpisodeName));
		}
	}

	private void ReleaseDisconnectPause()
	{
		_disconnectWaiting.Clear();
		_pausedForDisconnect = false;
		_disconnectDialogShown = false;
		MpCornerNotifications.HideDisconnect();
		try
		{
			var timeManager = LazyManager<TimeManager>.IsInitialized ? LazyManager<TimeManager>.Current : null;
			if (timeManager != null && !_wasPausedBeforeDisconnect && timeManager.ForcedPause)
			{
				_applyingDisconnectPause = true;
				try
				{
					timeManager.ForcedPause = false;
					return;
				}
				finally
				{
					_applyingDisconnectPause = false;
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ReleaseDisconnectPause failed: {ex.Message}");
		}
	}

	public static void ContinueWithoutDisconnectedPlayer()
	{
		_instance?.ContinueWithoutPlayer();
	}

	public static void OnClientJoinStarted()
	{
		SignalSync.NotePeerJoined();
		MultiplayerState.RunOnMainThread(() =>
		{
			JoinLockCore();
		});
	}

	private static bool CloseJoinAttempt(int peerKey, bool success, bool keepForRecovery = false)
	{
		if (success)
		{
			return !HostPeerRegistry.AnyLoading();
		}
		if (keepForRecovery)
		{
			return HostPeerRegistry.NonReadyCount() == 0;
		}
		return HostPeerRegistry.Remove(peerKey) == 0;
	}

	private static void JoinLockCore()
	{
		var instance = _instance;
		if (instance == null || Net == null || !Net.IsActive || !Net.IsHost || instance._pausedForJoin)
		{
			return;
		}
		try
		{
			var timeManager = LazyManager<TimeManager>.Current;
			instance._wasPausedBeforeJoinLock = timeManager.ForcedPause;
			instance._hostOverrodePause = false;
			instance._pausedForJoin = true;
			if (!timeManager.ForcedPause)
			{
				instance._applyingJoinPause = true;
				try
				{
					timeManager.ForcedPause = true;
				}
				finally
				{
					instance._applyingJoinPause = false;
				}
			}
			NotifyStatic(MpStrings.Get("mp_player_joining_paused"));
		}
		catch (Exception ex)
		{
			MpLog.Error($"JoinLockCore failed: {ex.Message}");
		}
	}
}
