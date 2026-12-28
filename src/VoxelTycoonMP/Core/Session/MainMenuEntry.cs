using System;
using System.Collections.Generic;
using UnityEngine;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.AssetManagement;
using VoxelTycoon.Modding;
using VoxelTycoon.Serialization;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Точка входа мода в главном меню: поднимает сеть, поиск игр и Steam до загрузки мира.
public class MainMenuEntry : MainMenuMod
{
	public static NetSession Net;

	public static AutoDiscovery Discovery;

	public static SaveSync SaveSyncInstance;

	private Harmony _harmony;

	public static bool AbortedByDuplicate;

	/// <summary>Пак ещё не разрешён (менеджеры могли не успеть): мод НЕ прерывается,
	/// Resolve повторяется в OnUpdate. Аборт — только при настоящем дубле паков.</summary>
	public static bool ResolvePending;

	private float _nextResolveRetryAt;

	// живой прогон: момент первого кадра меню и отметка «действие выполнено»
	private float _liveTestMenuAt = -1f;

	private bool _liveTestActed;

	protected override void Initialize()
	{
		// живой прогон: флаги процесса читаются и применяются раньше первой записи в лог
		LiveTest.ParseCommandLine();
		if (LiveTest.Active)
		{
			LiveTest.ApplyProcessSettings();
		}
		// Игра перезагружает мод через Assembly.Load(bytes) на КАЖДОЙ постройке меню:
		// каждая загрузка меню = новая копия сборки. Счётчик общий на процесс (AppDomain),
		// чтобы по логам было видно, какая копия обрабатывала действие.
		int menuLoads = SharedState.Get<int>("VTMP.MenuLoads") + 1;
		SharedState.Set("VTMP.MenuLoads", menuLoads);
		MpLog.Info($"MENU-MOD init #{menuLoads} (game reloads the mod assembly on every menu build)");
		ModCompatibility.CacheGameVersion();
		GameFiles.Prepare();
		NetCopyMarker.SweepStale();
		// Роль/статус сессии живут в AppDomain-SharedState и переживают перезагрузку копии сборки:
		// сброс — в преамбуле, ДО ранних выходов из Initialize (аборт по дублю паков ниже), иначе
		// после нештатного выхода из сессии хоста слот остался бы Role=Host/State=Hosting при выключенном моде.
		SessionController.ResetToSolo("app start");
		// Первая копия сборки регистрирует маршрутизацию окон: на меню со второй загрузки типы поздних
		// копий движок создать не может (AddComponent NRE), первая — работает всегда.
		MpUiRoute.InstallFromFirstCopy();
		try
		{
			if (!ActivePackResolver.Resolve(out var kind, out var id, out var duplicateInfo))
			{
				if (duplicateInfo != null)
				{
					AbortedByDuplicate = true;
					MpLog.Error($"MULTIPLAYER MOD ABORTED: ambiguous installation ({duplicateInfo}) — disable one copy");
					MultiplayerState.StatusText = MpStrings.Get("mp_pack_duplicate", duplicateInfo);
					return;
				}
				// не дубль и не разрешено: почти наверняка менеджеры паков ещё не готовы.
				// Кнопка и мод живут, Resolve повторится в OnUpdate.
				ResolvePending = true;
				_nextResolveRetryAt = Time.unscaledTime + 1f;
				MpLog.Info("Active multiplayer pack not ready yet — will retry each second");
			}
			else
			{
				MpLog.Info($"Active multiplayer pack resolved: {kind}:{id}, build {MpLog.BuildId}");
			}
			if (SteamSnsTransport.SteamAvailable)
			{
				SteamLobby.EnsureListeners();
			}
			SharedState.Set("VTMP.BeginSteamJoin", new Action<ulong, string>(MainMenuFrame_AddMenuItems_Patch.JoinPeerViaSteam));
			// один подписчик на процесс: повторная Initialize не дублирует toast
			if (SharedState.Raw("VTMP.LobbyCodeHooked") == null)
			{
				SharedState.Set("VTMP.LobbyCodeHooked", true);
				SteamLobby.NotifyLobbyCode += code =>
				{
					try
					{
						// живой прогон не кликает диалог, а модальное окно перекрывает окна,
						// которые снимает UI-контроль; код комнаты и так есть в логе и SessionHud
						if (LiveTest.Active)
						{
							MpLog.Info($"LIVETEST: lobby dialog suppressed (code {code})");
							return;
						}
						ModEntry.ShowNotification(MpStrings.Get("mp_lobby_created_toast") + " "
							+ MpStrings.Get("mp_lobby_created_hint", code));
					}
					catch (Exception ex)
					{
						MpLog.Dbg($"MainMenuEntry.Initialize failed: {ex.Message}");
					}
				};
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ActivePackResolver init failed: {ex.Message}");
		}
		try
		{
			_harmony = new Harmony("voxeltycoonmp.mainmenu");
			_harmony.CreateClassProcessor(typeof(MainMenuFrame_AddMenuItems_Patch)).Patch();
			_harmony.CreateClassProcessor(typeof(MainMenuFrame_Continue_Patch)).Patch();
			_harmony.CreateClassProcessor(typeof(SaveManager_StartNewGame_Patch)).Patch();
			_harmony.CreateClassProcessor(typeof(SaveManager_Load_Patch)).Patch();
			// Настройки игры (список модов) открываются ещё в главном меню: здесь нужен
			// тот же патч, что применяется из ModEntry.PatchClasses уже в мире.
			_harmony.CreateClassProcessor(typeof(MainMenuLoadedPackTracker_Patch)).Patch();
		}
		catch (Exception ex)
		{
			MpLog.Error($"MainMenuEntry.Initialize failed: {ex}");
		}
		try
		{
			Discovery = new AutoDiscovery(MpSettings.DisplayName, 0);
			Discovery.Start(announce: false);
		}
		catch (Exception ex)
		{
			MpLog.Error($"Failed to start LAN search: {ex.Message}");
		}
		// окно сети живёт в первой копии сборки, а её Discovery после первого входа в мир
		// навсегда null: публикуем пиры делегатом в AppDomain-слоте (тип BCL, межкопийные
		// приведения не нужны) — каждая Initialize ставит слот на живой Discovery своей
		// копии, паттерн «VTMP.BeginSteamJoin» выше
		SharedState.Set("VTMP.UI.DiscoveryPeers", new Func<string[]>(DiscoveryPeerLines));
		MpUpdateChecker.EnsureAutomaticCheck();
	}

	// пиры СВОЕГО Discovery строками «адрес\u001Fимя» для окна сети другой копии сборки:
	// формат разбирает NetworkHomeWindow.GetFoundPeers (PeerFieldSeparator)
	private static string[] DiscoveryPeerLines()
	{
		try
		{
			var peers = Discovery?.GetPeers();
			if (peers == null || peers.Count == 0)
			{
				return Array.Empty<string>();
			}
			var lines = new string[peers.Count];
			for (int i = 0; i < peers.Count; i++)
			{
				lines[i] = peers[i].Address + '\u001F' + peers[i].DisplayName;
			}
			return lines;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"DiscoveryPeerLines failed: {ex.Message}");
			return Array.Empty<string>();
		}
	}

	public static void EnsureClientInfrastructure()
	{
		try
		{
			Net ??= new NetSession();
			// не только «экземпляр есть», но и «pump реально крутится»: после выхода из мира он остановлен,
			// а ссылка на экземпляр жива — вход заново получал мёртвый pump и не видел SaveOffer хоста
			if (SaveSyncInstance == null || !SaveSync.PumpActive)
			{
				SaveSyncInstance = new SaveSync(Net);
				SaveSyncInstance.Start();
				MpLog.Info("SaveSync: pump (re)started for join");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"EnsureClientInfrastructure failed: {ex.Message}");
		}
	}

	protected override void OnUpdate()
	{
		if (LiveTest.Active)
		{
			TickLiveTest();
		}
		if (ResolvePending && Time.unscaledTime >= _nextResolveRetryAt)
		{
			_nextResolveRetryAt = Time.unscaledTime + 1f;
			try
			{
				if (ActivePackResolver.Resolve(out var packKind, out var packId, out var duplicateInfo))
				{
					ResolvePending = false;
					MpLog.Info($"Active multiplayer pack resolved (retry): {packKind}:{packId}, build {MpLog.BuildId}");
				}
				else if (duplicateInfo != null)
				{
					ResolvePending = false;
					AbortedByDuplicate = true;
					MpLog.Error($"MULTIPLAYER MOD ABORTED (retry): ambiguous installation ({duplicateInfo}) — disable one copy");
					MultiplayerState.StatusText = MpStrings.Get("mp_pack_duplicate", duplicateInfo);
					return;
				}
			}
			catch (Exception ex)
			{
				MpLog.Error($"Pack resolve retry failed: {ex}");
			}
		}
		if (AbortedByDuplicate)
		{
			return;
		}
		MultiplayerState.PumpMainThreadActions();
		MpUpdateChecker.Tick(true);
		SteamSnsTransport.Tick();
		// приглашение, принятое в одиночной игре, продолжает вход из меню
		SteamLobby.ResumePendingInvite();
		// исход чекпоинта при закрытии партии: тост в сцене мира гибнет при смене сцены,
		// сообщение ждало меню
		string pendingNotice = MultiplayerState.TakePendingNotice();
		if (pendingNotice != null)
		{
			ShowStatus(pendingNotice);
		}
		if (SaveSyncInstance != null)
		{
			while (SaveSyncInstance.StatusMessages.TryDequeue(out string queued))
			{
				ShowStatus(queued);
			}
		}
		MainMenuFrame_AddMenuItems_Patch.RefreshLiveDialog();
		// пункт «переподключиться»: отсчёт/видимость — тик меню-сессии, патчем игровой
		// Harmony недостижим (032-F1)
		MainMenuFrame_Update_Patch.UpdateReconnectItem();
	}

	protected override void Deinitialize()
	{
		// отмена билета — ТОЛЬКО вне живого джойна: хост держит на нас BeginAuthSession
		// и мониторит отзыв билета до конца сессии; отмена здесь на смене сцены меню→мир
		// гасила этот мониторинг и порождала canceled-колбэк на каждый вход
		try
		{
			SteamLobby.ReleaseListeners();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MainMenuEntry.Deinitialize: SteamLobby.ReleaseListeners failed: {ex.Message}");
		}
		// →меню гасит сеть, НО НЕ ВО ВРЕМЯ ДЖОЙНА. Deinitialize меню
		// срабатывает и при смене сцены меню→игра — в живом прогоне это
		// убило клиентское соединение ровно на переходе (лог: SNS transport stopped
		// сразу за LoadingWorld) → stale client role -> solo: у клиента нет карты,
		// игроков, хост видит обрыв. Guard: клиент в потоке джойна = не трогаем
		bool joinInFlight = SessionController.Role == SessionRole.Client
			&& (SessionController.State == SessionState.Connecting
				|| SessionController.State == SessionState.ReceivingCheckpoint
				|| SessionController.State == SessionState.LoadingWorld
				|| SessionController.State == SessionState.Ready);
		try
		{
			Discovery?.Stop();
			Discovery = null;
		}
		catch (Exception exDisc)
		{
			MpLog.Dbg($"MainMenuEntry.Deinitialize failed near Discovery.Stop: {exDisc.Message}");
		}
		if (joinInFlight)
		{
			MpLog.Info("MENU-DEINIT: клиент в потоке джойна — сеть/насос/билет НЕ останавливаю (сцена меню→игра)");
			var menuHarmony = _harmony;
			if (menuHarmony != null)
			{
				menuHarmony.UnpatchAll("voxeltycoonmp.mainmenu");
			}
			return;
		}
		try
		{
			SteamIdentity.Shutdown();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MainMenuEntry.Deinitialize: SteamIdentity.Shutdown failed: {ex.Message}");
		}
		try
		{
			SaveSyncInstance?.Stop();
			SaveSyncInstance = null;
		}
		catch (Exception exPump)
		{
			MpLog.Dbg($"MainMenuEntry.Deinitialize failed near SaveSyncInstance.Stop: {exPump.Message}");
		}
		try
		{
			Net?.Stop();
			Net = null;
		}
		catch (Exception exNet)
		{
			MpLog.Dbg($"MainMenuEntry.Deinitialize failed near Net.Stop: {exNet.Message}");
		}
		var harmony = _harmony;
		if (harmony != null)
		{
			harmony.UnpatchAll("voxeltycoonmp.mainmenu");
		}
	}

	// Живой прогон, копия меню: по истечении стартовой задержки хост грузит сейв с намерением
	// хостить, гость входит по адресу. Дальше сцену ведёт мировая копия сборки
	private void TickLiveTest()
	{
		if (_liveTestMenuAt < 0f)
		{
			_liveTestMenuAt = Time.realtimeSinceStartup;
		}
		// гость уже отыграл своё время и вернулся в меню (хост не вернулся): мировой тик
		// здесь не идёт, поэтому таймер прогона проверяется по общему дедлайну процесса
		if (!LiveTest.IsHost)
		{
			double guestDeadline = SharedState.Get<double>("VTMP.LiveTest.GuestDeadline");
			if (guestDeadline > 0.0 && Time.realtimeSinceStartup >= guestDeadline)
			{
				MpLog.Info($"LIVETEST: menu role={LiveTest.Role} time is up after session end — quitting");
				Application.Quit();
				return;
			}
		}
		if (_liveTestActed || Time.realtimeSinceStartup - _liveTestMenuAt < LiveTest.StartDelaySeconds)
		{
			return;
		}
		_liveTestActed = true;
		MpLog.Info($"LIVETEST: menu role={LiveTest.Role} — "
			+ (LiveTest.IsHost ? $"hosting '{LiveTest.Save}'" : $"joining {LiveTest.JoinAddress}"));
		if (LiveTest.IsHost)
		{
			if (LiveTest.NewGame)
			{
				StartLiveTestNewGame();
				return;
			}
			SessionController.SetHostIntent("coop");
			if (!LiveTest.LoadTestSave())
			{
				// мир не загрузится: процесс закрывается сам, иначе обвязка ждала бы его до таймаута
				Application.Quit();
			}
		}
		else
		{
			MainMenuFrame_AddMenuItems_Patch.JoinByAddress(LiveTest.JoinAddress);
		}
	}

	// Live-дым 0.90: создать новый мир из главного меню без кликов. Нужен для регрессии
	// CityRoadSpawner/City.Grow/CityRoadSpawner.SpawnRoad после обновления 25.12.
	private static void StartLiveTestNewGame()
	{
		try
		{
			var packIds = new List<PackId>();
			foreach (var pack in LazyManager<PackManager>.Current.GetPacks())
			{
				packIds.Add(pack.Id);
			}
			EnabledPacksPerSaveHelper.SetEnabledPackIds(packIds);
			var settings = WorldSettings.PreFilled();
			settings.SeedString = "vtmp-newgame-smoke";
			MpLog.Info($"LIVETEST: menu role=host — starting new game seed={settings.SeedString}");
			SaveManager.StartNewGame("GameScene", settings);
		}
		catch (Exception ex)
		{
			MpLog.Error($"LIVETEST new game failed: {ex}");
			Application.Quit();
		}
	}

	private static void ShowStatus(string message)
	{
		try
		{
			MpCornerNotifications.ShowMessage(message);
		}
		catch (Exception ex)
		{
			MpLog.Error($"ShowStatus failed: {ex}");
		}
	}
}
