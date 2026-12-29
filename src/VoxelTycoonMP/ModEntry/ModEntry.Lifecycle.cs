using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Game;
using VoxelTycoon.Researches;
using VoxelTycoon.SceneControl;
using VoxelTycoon.Serialization;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Жизненный цикл мода: Initialize/Deinitialize, чтение-запись состояния, старт игры, пауза при потере хоста.
public partial class ModEntry
{
	private Action<Research> _researchHandler;

	private Action<Vehicle, VehicleManagerChangedEventType> _vehicleChangedHandler;

	private Action<VehicleRoute> _routeCreatedHandler;

	private Action<VehicleRoute> _routeRemovedHandler;

	private Action<Vehicle, VehicleRoute> _routeChangedHandler;

	private Action<Vehicle, VehicleRoute> _routeSetHandler;

	private Action<Building> _buildingRemovedHandler;

	private Action<Building> _buildingBuiltHandler;

	private Action<float> _timeScaleHandler;

	private Action<bool> _pausedHandler;

	private readonly Dictionary<int, int> _lastVehicleRouteIds = new();

	private string _pendingIntentMode;

	private float _lastFrameAt;

	private int _gc0;

	private int _gc1;

	private int _gc2;

	private float _lastFreezeLogAt;

	private static void PauseWorldForLostHost()
	{
		try
		{
			TimeSyncState.ApplyingFromNetwork = true;
			try
			{
				if (LazyManager<TimeManager>.IsInitialized)
				{
					LazyManager<TimeManager>.Current.ForcedPause = true;
				}
			}
			finally
			{
				TimeSyncState.ApplyingFromNetwork = false;
			}
			MpLog.Info("LINK-LOST: мир поставлен на паузу до ответа хоста");
		}
		catch (Exception ex)
		{
			MpLog.Error($"PauseWorldForLostHost: {ex.Message}");
		}
	}

	private static void UnfreezeAfterHostReturn()
	{
		try
		{
			if (!MultiplayerState.ClientFrozen)
			{
				return;
			}
			MultiplayerState.ClientFrozen = false;
			ReconnectOverlay.CloseOverlay();
			try
			{
				// OnHostReturned, а не просто Stop: хост ожил без реджойна — вернуть
				// клиенту Ready, иначе он остаётся в Reconnecting до конца сессии
				_instance?._reconnect.OnHostReturned();
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"ModEntry.UnfreezeAfterHostReturn: _reconnect.OnHostReturned failed: {ex.Message}");
			}
			TimeSyncState.ApplyingFromNetwork = true;
			try
			{
				if (LazyManager<TimeManager>.IsInitialized && !TimeSyncState.HostForcedPause.HasValue)
				{
					LazyManager<TimeManager>.Current.ForcedPause = false;
				}
			}
			finally
			{
				TimeSyncState.ApplyingFromNetwork = false;
			}
			MpLog.Info("LINK-RECOVERED: заморозка снята — хост отвечает");
		}
		catch (Exception ex)
		{
			MpLog.Error($"UnfreezeAfterHostReturn: {ex.Message}");
		}
	}

	// Копия мода из прошлого мира, которую игра забыла разобрать: из списков игры она убрана, здесь
	// снимается то, что пережило бы её, — патчи (повторная установка их удваивает) и обработчик выхода
	private void RetirePreviousCopies()
	{
		if (ModManagerGuard.DropPreviousCopies(this).Count == 0)
		{
			return;
		}
		// в списках игры может стоять оболочка загрузчика, поэтому сам экземпляр берётся отсюда
		if (_instance != null)
		{
			Application.wantsToQuit -= _instance.OnApplicationWantsToQuit;
		}
		ShutdownStep(() => new Harmony(HarmonyId).UnpatchAll(HarmonyId));
	}

	// Вызывается на каждую загрузку мира: подписки, сброс состояния прошлого мира, патчи
	// Harmony, затем привязка к сессии (клиент в игре / отложенное намерение хостить / соло).
	protected override void Initialize()
	{
		RetirePreviousCopies();
		// -= перед += : Initialize зовётся на каждую загрузку мира, повторная подписка
		// без отписки дублировала запросы OutcomeQuery после N миров
		PendingCommands.UnknownOutcomesPresent -= SendOutcomeQueryIfClient;
		PendingCommands.UnknownOutcomesPresent += SendOutcomeQueryIfClient;
		// Хост при закрытии окна: MainMenuController уже подписан на wantsToQuit и прячет
		// окно; наш обработчик идёт после него, сохраняет партию и либо пускает выход,
		// либо возвращает окно и отменяет закрытие. -= перед +=: Initialize зовётся на
		// каждую загрузку мира, повторная подписка дублировала бы обработчик.
		try
		{
			Application.wantsToQuit -= OnApplicationWantsToQuit;
			Application.wantsToQuit += OnApplicationWantsToQuit;
			_quitHooksReady = true;
		}
		catch (Exception ex)
		{
			_quitHooksReady = false;
			MpLog.Error($"ModEntry.Initialize: wantsToQuit subscribe failed: {ex.Message}");
		}
		try
		{
			// мировая копия загружена: приглашение Steam, принятое в одиночной игре,
			// откладывается до главного меню (SteamLobby.DeferInviteWhileInWorld)
			SteamLobby.NoteWorldCopy(true);
			if (SteamSnsTransport.SteamAvailable)
			{
				SteamLobby.EnsureListeners();
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ModEntry.Initialize failed: {ex.Message}");
		}
		_instance = this;
		NetSession.CommandSent -= PendingCommands.OnSent;
		NetSession.CommandSent += PendingCommands.OnSent;
		NetSession.CommandEnricher = ObjectVersions.EnrichWithVersions;
		ResetStateForNewWorld();
		TerrainSync.Attach(_terrainSync);
		InstallRemovalCallbacks();
		try
		{
			_harmony = new Harmony(HarmonyId);
		}
		catch (Exception ex)
		{
			MpLog.Error($"Failed to create Harmony instance: {ex}");
			_harmony = null;
		}
		// Патчи — только при живом Harmony; привязка к сессии ниже от них не зависит:
		// даже без Harmony мир получает чистую роль (solo/продолжение клиента) и Net,
		// а не живёт с несброшенным состоянием прошлой сессии
		if (_harmony != null)
		{
			foreach (var patchClass in PatchClasses)
			{
				TryApplyPatch(patchClass);
			}
		}
		// TrackRemoverGuard удалён — Install был no-op с (generic code
		// sharing Mono делает патч CanRemoveInternal небезопасным), мёртвый код снесён
		AttachToSession();
	}

	private void ResetStateForNewWorld()
	{
		// Сборка мода одна на весь процесс, поэтому слот и авторство прошлого мира доживают до нового.
		// Read, который назначает слот, игра зовёт только для сейва с данными мода: без сброса мир из
		// обычного сейва записывался бы в файл прошлой партии
		MpWorldSave.Reset();
		AuthorshipRegistry.Reset();
		ObjectVersions.ClientApply(null, null);
		MultiplayerState.WorldInstanceId = Guid.NewGuid().ToString("N");
		WorldExtension.ResetPending();
		RemovalPlanStore.Clear();
		BuildingRegistry.Initialize();
		BuildingRegistry.Rebuild();
		_lastVehicleRouteIds.Clear();
		_saveRequestAt.Clear();
		_saveRequestQueue.Clear();
		_saveDialogFreshCopy.Clear();
		_buildingRemovalAttempts.Clear();
		_fleetChunkAccumulator = null;
		_fleetExpectedChunk = 0;
		_fleetTotalChunks = 0;
		_fleetLastChunkAt = -999f;
		_resyncKeyNextAt.Clear();
		SteamIdentityRegistry.Clear();
		RemovalFlow.ResetClient();
		RemovalConfirmDialog.Reset();
		OperationStreams.OnWorldStarted();
		MpTaint.OnWorldStarted();
		MpLog.Info($"World instance: {MultiplayerState.WorldInstanceId}, party {MultiplayerState.SessionId}");
	}

	// Как RemovalFlow исполняет подтверждённый план сноса: сам снос и перестройка путей.
	private void InstallRemovalCallbacks()
	{
		RemovalFlow.ApplyDemolishPayload = payload =>
		{
			if (_demolitionSync.Apply(payload) && Net.HasAudience())
			{
				Net.Broadcast(MpJson.Serialize(payload));
			}
		};
		RemovalFlow.ApplyTrackRebuildPayload = payload =>
		{
			// defence in depth: RemovalFlow уже проверил вложенный payload (право Tracks,
			// caps, режим миграции); повторяем право/guard на самом применителе, чтобы
			// другой/будущий вызов не исполнил TrackBuildConfirmed без права Tracks.
			if (!Permissions.Tracks || ModeMigration.MutationsBlocked)
			{
				MpLog.Info("REMOVAL-APPLY-DENIED: track payload without Tracks right or during mode migration");
				MpOpContext.Reject("no_rights_tracks");
				return;
			}
			var company = CompanyOfActorOrFallback(payload.CompanyId);
			if (company == null && (CompanyRegistry.IsSeparate || ReplayingJournal))
			{
				MpLog.Info("REMOVAL-APPLY-DENIED: track payload without company");
			}
			else
			{
				TrackSync.Apply(payload, company);
			}
		};
	}

	// Мир загружен внутри уже идущей сессии (клиент) — продолжаем её; было намерение хостить —
	// откладываем до OnGameStarted; иначе одиночная игра.
	private void AttachToSession()
	{
		try
		{
			string hostIntent = SessionController.ConsumeHostIntent();
			Net = new NetSession();
			if (SessionController.Role == SessionRole.Client && Net.IsActive && Net.IsConnected)
			{
				_saveSync = new SaveSync(Net);
				_saveSync.Stop();
				MpLog.Info($"SESSION client continues in game phase (state={SessionController.State})");
			}
			else if (SessionController.Role == SessionRole.Client)
			{
				MpLog.Info("SESSION stale client role without connection -> solo");
				SessionController.Transition(SessionRole.Off, SessionState.Solo, "stale client role");
			}
			else if (hostIntent != null)
			{
				_pendingIntentMode = hostIntent;
				MpLog.Info($"SESSION host intent deferred to OnGameStarted (mode={hostIntent})");
			}
			else
			{
				SessionController.Transition(SessionRole.Off, SessionState.Solo, "no intent");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"Session attach failed: {ex}");
			SessionController.Transition(SessionRole.Off, SessionState.Solo, "attach error");
		}
	}

	// перед чтением сейва: после него игра уже не помнит, на какой версии он записан
	protected override void OnGameStarting()
	{
		StartupStep("world version", WorldVersion.BeginWorld);
	}

	protected override void Read(StateBinaryReader reader)
	{
		WorldExtension.Read(reader);
	}

	protected override void Write(StateBinaryWriter writer)
	{
		WorldExtension.Write(writer);
	}

	private static string ActivePackLabel()
	{
		return ActivePackResolver.HasStored
			? $"{ActivePackResolver.StoredKind}:{ActivePackResolver.StoredId}"
			: "<pack unresolved>";
	}

	protected override void OnGameStarted()
	{
		// первый кадр после загрузки мира не «фриз»: _lastFrameAt переживает загрузку
		// и отсчитывал 20-30 с создания мира как FRAME FREEZE (замер, а не ошибка мода)
		_lastFrameAt = 0f;
		MpLog.Info($"ModEntry initialized: {ActivePackLabel()}, build {MpLog.BuildId}");
		ModCompatibility.CacheGameVersion();
		GameFiles.Prepare();
		// каждый шаг изолирован (зеркало ShutdownStep в Deinitialize): раньше один
		// try/catch на всё тело позволял сбою середины (мета партии, MoneySync) молча
		// пропустить SubscribeGameEvents/AnnounceClientReady — сессия жила
		// наполовину инициализированной при одной строке лога
		StartupStep("building registry", BuildingRegistry.Rebuild);
		StartupStep("ext apply", WorldExtension.ApplyOnGameStarted);
		StartupStep("ownership reset", OwnershipPolicy.ResetAll);
		StartupStep("replacement reset", ReplacementPolicy.Reset);
		// права прошлой сессии (в т.ч. применённые гостем по PermissionSync) не текут
		// в новый мир: без сейва LoadPartyRulesOnWorldStart их не перезапишет, и первый
		// PersistToMeta записал бы чужие правила в мету нового мира
		StartupStep("permissions reset", Permissions.Reset);
		// прошлый мир процесса не течёт в новый: верифицированный
		// сейв другого мира разрешался метой в новом мире (белый список A над B).
		// После первого сейва/автосейва ЭТОГО мира значение снова выставится сейвом.
		MultiplayerState.LastVerifiedSave = null;
		StartupStep("op journal start", () => OpJournal.StartWorld(MpWorldSave.CurrentSlotFilename ?? "mp"));
		// громкая сверка критичных приватных членов игры (страховка
		// от тихой деградации после обновлений Steam)
		StartupStep("reflection smoke", () => ReflectionSmoke.Run());
		StartupStep("map overlay start", MapOverlayController.OnWorldStarted);
		StartupStep("update watch", WatchFirstUpdates);
		StartupStep("world generation log", LogWorldGeneration);
		StartupStep("crash journal replay", ReplayJournalAfterCrash);
		if (_pendingIntentMode != null)
		{
			string pendingIntentMode = _pendingIntentMode;
			_pendingIntentMode = null;
			StartupStep("begin hosting", () => BeginHosting($"intent:{pendingIntentMode}"));
		}
		if (Net != null && Net.IsActive && Net.IsHost)
		{
			StartupStep("company ensure main", () => CompanyRegistry.EnsureMain());
		}
		else
		{
			StartupStep("company client ready", CompanyClient.OnWorldReady);
		}
		if (Net != null && Net.IsActive && !Net.IsHost)
		{
			StartupStep("client autosave suppress", () =>
			{
				var scene = SceneController.Current;
				var controller = scene as GameController;
				if (controller != null)
				{
					controller.SuppressAutosave = true;
					MpLog.Info("Client: autosave suppressed (host owns the world)");
				}
			});
		}
		if (Net != null && Net.IsActive && Net.IsHost)
		{
			StartupStep("party rules load", LoadPartyRulesOnWorldStart);
		}
		StartupStep("money sync init", () => MoneySync.Initialize(Company.Current));
		StartupStep("game events subscribe", SubscribeGameEvents);
		if (Net != null && Net.IsActive && !Net.IsHost)
		{
			StartupStep("client ready announce", AnnounceReadyInSameWorld);
		}
		if (Net != null && Net.IsActive && Net.IsHost)
		{
			// один вызов на хоста в любой конфигурации: с аудиторией маршруты должны
			// быть запомнены ДО OnClientReady (внутри него ResyncWorldFor шлёт все
			// маршруты), без аудитории наборы нужны tombstone-веткам позже в сессии
			StartupStep("remember routes", RememberExistingRoutes);
			if (Net.HasAudience())
			{
				StartupStep("on client ready", () => OnClientReady());
			}
			StartupStep("zombie cleanup", CleanupZombieVehicles);
		}
	}

	private void WatchFirstUpdates()
	{
		SceneController.Current.StartCoroutine(ModManagerGuard.Watch(() => _updatesSeen, ModManagerGuard.ReviveCurrent));
	}

	// Игроки сообщали о разных биомах у хоста и гостя. Биом игра считает из настроек мира (они приходят
	// в сейве) и файлов биомов на диске, а файлы базовой игры при входе не сверяются: разные файлы под
	// одним номером версии дают разную землю. map — биомы сеткой вокруг старта: совпал у хоста и гостя —
	// земля одна; разошёлся — виноватого видно в остальной строке
	private static void LogWorldGeneration()
	{
		var settings = WorldSettings.Current;
		var biomes = new List<string>();
		foreach (var biome in Manager<BiomeManager>.Current.GenerationBiomes)
		{
			biomes.Add($"{Path.GetFileNameWithoutExtension(biome.AssetUri)}({biome.Temperature:0.##};{biome.Humidity:0.##};"
				+ $"{biome.Probability:0.##};{biome.ClimateTag};{ColorUtility.ToHtmlStringRGB(biome.CoverColor)})");
		}
		const int step = 100;
		const int radius = 10 * step;
		var map = new StringBuilder();
		for (int x = -radius; x <= radius; x += step)
		{
			for (int z = -radius; z <= radius; z += step)
			{
				map.Append(Manager<WorldManager>.Current.GetBiome(new Xz(x, z)).AssetUri).Append('|');
			}
		}
		MpLog.Info($"WORLD-GEN: game {Application.version}/{Application.buildGUID} seed={settings.Seed} generator={settings.GeneratorId} "
			+ $"region={settings.RegionSizeMultiplier:0.##} map={PositionBinary.Fnv1a(map.ToString()):x16} biomes={string.Join(", ", biomes)}");
	}

	// Зеркало ShutdownStep для старта мира: сбой одного шага не должен срывать
	// остальные (ClientReady и подписки важнее соседнего шага) — отказ логируется
	// громко (Error): стартовая деградация видна, а не тонет в Dbg.
	private static void StartupStep(string name, Action step)
	{
		try
		{
			step();
		}
		catch (Exception ex)
		{
			MpLog.Error($"OnGameStarted: step '{name}' failed: {ex}");
		}
	}

	// Хост: правила пати и права по умолчанию из меты сейва, своя запись в списке игроков.
	private static void LoadPartyRulesOnWorldStart()
	{
		// Каскад тот же, что Permissions.MetaSaveFilename (LoadHostPartyRules рассчитывает
		// получить то же имя слота). Среднее звено мёртво только при вызове из OnGameStarted
		// (там выше LastVerifiedSave обнулён), но живо при позднем вызове из настроек
		// (MpSettingsTab -> BeginHosting -> LoadHostPartyRules): свежий мир после ручного
		// сейва/автосейва ещё не имеет CurrentSlotFilename, и LastVerifiedSave — единственное
		// имя файла этого мира; слот загрузки — первый источник, когда мир открыт из файла
		string saveFilename = MpWorldSave.CurrentSlotFilename ?? MultiplayerState.LastVerifiedSave ?? MultiplayerState.SelectedSaveFilename;
		if (!string.IsNullOrEmpty(saveFilename))
		{
			MpMeta.LoadOrCreate(saveFilename);
			Permissions.Buildings = MpMeta.Current.DefaultBuildings;
			Permissions.Tracks = MpMeta.Current.DefaultTracks;
			Permissions.Demolish = MpMeta.Current.DefaultDemolish;
			Permissions.Vehicles = MpMeta.Current.DefaultVehicles;
			Permissions.Terrain = MpMeta.Current.DefaultTerrain;
			Permissions.Electrification = MpMeta.Current.DefaultElectrification;
			Permissions.Research = MpMeta.Current.DefaultResearch;
			Permissions.RegionLicense = MpMeta.Current.DefaultRegionLicense;
			Permissions.Finance = MpMeta.Current.DefaultFinance;
			Permissions.OwnCompanyOnly = MpMeta.Current.OwnCompanyOnly;
			Permissions.PersonalAuthorshipOnly = MpMeta.Current.PersonalAuthorshipOnly;
			MpLog.Info($"Party rules loaded for {saveFilename}");
		}
		else
		{
			// мир без файла (новая игра): правила партии — по умолчанию, а не прошлого мира
			MpMeta.ResetRulesToDefaults();
		}
		PlayerRegistry.SetSelf(MpSettings.DisplayName, $"#{ColorUtility.ToHtmlStringRGB(MpSettings.PlayerColorOrAuto)}");
	}

	// Подписки на события игры. Обработчики хранятся в полях — Deinitialize отписывает их же.
	private void SubscribeGameEvents()
	{
		var timeManager = LazyManager<TimeManager>.Current;
		_timeScaleHandler = _ =>
		{
			BroadcastTimeSyncIfHost();
		};
		_pausedHandler = _ =>
		{
			if (_pausedForJoin && !_applyingJoinPause)
			{
				_hostOverrodePause = true;
			}
			BroadcastTimeSyncIfHost();
		};
		timeManager.TimeScaleChanged += _timeScaleHandler;
		timeManager.PausedChanged += _pausedHandler;
		_buildingRemovedHandler = building =>
		{
			_demolitionSync.OnBuildingRemoved(building);
			_productionSync.Forget(building);
		};
		LazyManager<BuildingManager>.Current.BuildingRemoved += _buildingRemovedHandler;
		_buildingBuiltHandler = CityGrowthSync.OnBuildingBuilt;
		LazyManager<BuildingManager>.Current.BuildingBuilt += _buildingBuiltHandler;
		_researchHandler = research =>
		{
			ResearchSync.OnResearchCompletedHost(research);
		};
		LazyManager<ResearchManager>.Current.ResearchCompleted += _researchHandler;
		_vehicleChangedHandler = OnVehicleListChanged;
		LazyManager<VehicleManager>.Current.Changed += _vehicleChangedHandler;
		_routeCreatedHandler = OnRouteCreated;
		LazyManager<VehicleRouteManager>.Current.RouteCreated += _routeCreatedHandler;
		_routeRemovedHandler = route =>
		{
			MpLog.Info($"Route event: removed id={route.Id}");
			RouteSync.ClientCreatedIds.Remove(route.Id);
			RouteSync.SendRoute(route, removed: true);
		};
		LazyManager<VehicleRouteManager>.Current.RouteRemoved += _routeRemovedHandler;
		_routeChangedHandler = (vehicle, route) =>
		{
			MpLog.Info($"Route event: changed id={route?.Id ?? -1} by vehicle {(vehicle != null ? vehicle.Id : (-1))}");
			RouteSync.SendRouteDebounced(route);
			SendClientRouteEdit(route, vehicle);
		};
		LazyManager<VehicleRouteManager>.Current.RouteChanged += _routeChangedHandler;
		_routeSetHandler = OnRouteSet;
		LazyManager<VehicleRouteManager>.Current.RouteSet += _routeSetHandler;
	}

	private static void OnVehicleListChanged(Vehicle vehicle, VehicleManagerChangedEventType eventType)
	{
		// Раньше события сравнивались числами из декомпиляции (1 и 0) и были подписаны
		// как «покупка» и «продажа». В игре Bought = 0, Edited = 1, Removed = 2: авторство
		// клиентской покупки стиралось тем же событием Bought, а любая правка состава
		// переписывала автора на хоста.
		switch (eventType)
		{
			case VehicleManagerChangedEventType.Bought:
				// авторство ЛОКАЛЬНЫХ покупок; покупку клиента TryPurchaseVehicleForClient
				// записывает с актором ДО этого события — её не перезаписываем
				//. В реплее автор уже лежит в мете.
				if (!ReplayingJournal && vehicle != null && string.IsNullOrEmpty(AuthorshipRegistry.AuthorOfVehicle(vehicle.Id)))
				{
					AuthorshipRegistry.RecordVehicle(vehicle.Id, MpSettings.IdentityGuid);
				}
				break;
			case VehicleManagerChangedEventType.Edited:
				VehicleSync.SendLifecycleAdded(vehicle);
				break;
			case VehicleManagerChangedEventType.Removed:
				// продажа/удаление — авторство машины больше не нужно
				if (vehicle != null)
				{
					AuthorshipRegistry.ForgetVehicle(vehicle.Id);
				}
				break;
		}
	}

	private void OnRouteCreated(VehicleRoute route)
	{
		_knownRouteIds.Add(route.Id);
		MpLog.Info($"Route event: created id={route.Id} '{route.Name}'");
		RouteSync.SendRoute(route, removed: false);
		if (Net != null && Net.IsActive && !Net.IsHost && !RouteSync.SuppressRouteEvents && !RouteSync.SuppressSendDuringApply)
		{
			RouteSync.ClientCreatedIds.Add(route.Id);
		}
		SendClientRouteEdit(route, null);
	}

	/// <summary>Клиент: маршрут создан/изменён/назначен игроком ЛОКАЛЬНО (игра сама заводит именованный
	/// маршрут, когда у машины набирается расписание). SendRoute на клиенте молчит, поэтому хост об
	/// этом не узнавал вовсе: у него машина оставалась с «личным расписанием» без маршрута, и
	/// остальные машины/игроки маршрута не видели. Отправляем снимок расписания машины хосту —
	/// хост заведёт свой маршрут (id хоста) и снимет локальный id у клиента.</summary>
	private static void SendClientRouteEdit(VehicleRoute route, Vehicle vehicle)
	{
		try
		{
			var net = Net;
			if (net == null || !net.IsActive || net.IsHost || route == null || RouteSync.SuppressRouteEvents
				|| RouteSync.SuppressSendDuringApply)
			{
				return;
			}
			var target = vehicle;
			if (target == null)
			{
				var members = route.Vehicles;
				if (members == null || members.Count == 0)
				{
					return;
				}
				target = members[0];
			}
			if (target == null || target.Route == null)
			{
				return;
			}
			RouteEditSync.MarkDirty(target);
		}
		catch (Exception swallowed)
		{
			MpLog.WorldFault("ModEntry.SendClientRouteEdit", swallowed);
		}
	}

	private void OnRouteSet(Vehicle vehicle, VehicleRoute route)
	{
		if (route != null)
		{
			MpLog.Info($"Route event: set id={route.Id} on vehicle {(vehicle != null ? vehicle.Id : (-1))}");
			if (vehicle != null)
			{
				try
				{
					_lastVehicleRouteIds[vehicle.Id] = route.Id;
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"ModEntry.OnRouteSet failed: {ex.Message}");
				}
			}
			RouteSync.SendRouteDebounced(route);
			SendClientRouteEdit(route, vehicle);
		}
		else if (vehicle != null
			&& vehicle.Route == null
			&& !RouteSync.SuppressRouteEvents
			&& _lastVehicleRouteIds.TryGetValue(vehicle.Id, out int previousRouteId))
		{
			// RouteSet(v,null) поднимается и при выходе из ЖИВОГО многоместного
			// маршрута: раньше tombstone «removed» сносил его у клиентов вместе с
			// задачами оставшихся машин. Живой маршрут — рассылаем
			// целиком (клиенты обновят состав), tombstone — только для мёртвого
			VehicleRoute liveRoute = null;
			try
			{
				var routeManager = LazyManager<VehicleRouteManager>.Current;
				liveRoute = routeManager?.FindById(previousRouteId);
			}
			catch (Exception exRoute)
			{
				MpLog.Dbg($"Route tombstone resolve: {exRoute.Message}");
			}
			if (liveRoute != null && liveRoute.Vehicles.Count > 0)
			{
				MpLog.Info(
					$"Route event: unset vehicle {vehicle.Id} from LIVE route {previousRouteId} — re-broadcast instead of tombstone");
				RouteSync.SendRouteDebounced(liveRoute);
			}
			else
			{
				MpLog.Info($"Route event: unset vehicle {vehicle.Id} from route {previousRouteId} (tombstone)");
				RouteSync.SendRouteById(previousRouteId, removed: true);
			}
		}
	}

	private void AnnounceReadyInSameWorld()
	{
		bool sameWorld = true;
		StartupStep("world check", () => sameWorld = SameWorldAsHost());
		if (sameWorld)
		{
			AnnounceClientReady();
			RemindAboutWorldVersion();
		}
	}

	// Клиент: мир загрузился таким же, как у хоста? Нет — играть в разных мирах нельзя: мир один раз
	// скачивается заново целиком, а если и это не помогло — выход в меню с объяснением
	private bool SameWorldAsHost()
	{
		var host = WorldCheck.Parse(MultiplayerState.HostWorldCheck);
		var own = host == null ? null : WorldCheck.Capture();
		if (own == null)
		{
			return true;
		}
		var difference = own.CompareWith(host);
		if (!difference.Any)
		{
			MpLog.Info($"WORLD-CHECK: мир как у хоста; {difference.Details}");
			MultiplayerState.WorldDownloadedAgain = false;
			return true;
		}
		bool again = !MultiplayerState.WorldDownloadedAgain;
		MpLog.Error($"WORLD-CHECK: мир НЕ как у хоста, {(again ? "скачиваю заново" : "второй раз подряд — выход в меню")}; {difference.Details}");
		MultiplayerState.WorldDownloadedAgain = again;
		// долгая загрузка мира — не молчание хоста (как в AnnounceClientReady)
		NetSession.RestartHostSilence();
		// после первого кадра: из OnGameStarted сцену менять рано
		MultiplayerState.RunOnMainThread(() =>
		{
			if (again)
			{
				// как при потере хоста: мир, который сейчас заменят, стоит на паузе и команд не шлёт
				PauseWorldForLostHost();
				MultiplayerState.ClientFrozen = true;
				_saveSync?.ForgetPieces();
				NotifyStatic(MpStrings.Get("mp_world_reloading"));
				// вход мог сам быть переподключением: Start при открытом окне ничего не делает
				_reconnect.Stop();
				_reconnect.Start();
			}
			else
			{
				MultiplayerState.ClientFrozen = false;
				HandleHostDisconnected(difference.MessageKey);
			}
		});
		return false;
	}

	// Клиент: мир загружен — сообщить хосту и перевести сессию в Ready.
	private void AnnounceClientReady()
	{
		// большой мир грузится дольше 30 с; без этого первый же кадр принимал законное молчание хоста
		// за обрыв: гость сам рвал связь и качал весь сейв второй раз
		NetSession.RestartHostSilence();
		Net.SendToHost(MpJson.Serialize(new NetMessage
		{
			Type = MsgType.ClientReady
		}));
		MpLog.Info(
			"ClientReady queued (pack "
				+ $"{(ActivePackResolver.HasStored ? $"{ActivePackResolver.StoredKind}:{ActivePackResolver.StoredId}" : "?")}, "
				+ $"build {MpLog.BuildId})");
		// загрузка сейва ставит порядок обхода каждому расписанию (VehicleSchedule.Read) и
		// выглядит как правка игрока: гость при входе слал хосту расписания всех машин, а в
		// раздельном режиме получал столько же отказов «принадлежит другой компании»
		RouteEditSync.Reset();
		SessionController.Transition(SessionRole.Client, SessionState.Ready, "client ready");
		_convergedSaveAt = Time.unscaledTime + 15f;
		try
		{
			if (MpSettings.Data.ShowChat)
			{
				NotifyStatic(MpStrings.Get("mp_chat_join_hint"));
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModEntry.AnnounceClientReady", swallowed);
		}
		MultiplayerState.JoinAttemptId = null;
		MultiplayerState.JoinCancelled = false;
	}

	// Маршруты загруженного мира заносятся в известные, а составы — в
	// _lastVehicleRouteIds: иначе else-ветка OnRouteSet для машин из сейва
	// (UI-отвязка) молча пропускает и rebroadcast живого маршрута, и tombstone —
	// состав маршрута расходится с клиентами. События RouteSet при загрузке
	// приходят ДО подписки мода, поймать их иначе нельзя.
	private void RememberExistingRoutes()
	{
		try
		{
			var routes = LazyManager<VehicleRouteManager>.Current.Routes;
			for (int i = 0; i < routes.Count; i++)
			{
				var route = routes[i];
				_knownRouteIds.Add(route.Id);
				var vehicles = route.Vehicles;
				if (vehicles == null)
				{
					continue;
				}
				for (int v = 0; v < vehicles.Count; v++)
				{
					var vehicle = vehicles[v];
					if (vehicle != null)
					{
						_lastVehicleRouteIds[vehicle.Id] = route.Id;
					}
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ModEntry.RememberExistingRoutes failed: {ex.Message}");
		}
	}

	private static void BroadcastTimeSyncIfHost(bool forceClock = false)
	{
		if (Net != null && Net.IsActive && Net.IsHost)
		{
			var timeManager = LazyManager<TimeManager>.Current;
			var lighting = Manager<LightingManager>.Current;
			float lightingHour = lighting != null ? lighting.Hour : -1f;
			bool lightingHold = lighting != null && lighting.HoldTime;
			var message = new NetMessage
			{
				Type = MsgType.TimeSync,
				TimeScale = timeManager.TimeScale,
				ForcedPause = timeManager.ForcedPause,
				ExpensesInflation = -1.0,
				WorldTime = timeManager.WorldTimeAsDouble,
				ForceClock = forceClock,
				WorldInstanceId = MultiplayerState.WorldInstanceId,
				WorldSeq = OperationStreams.WorldSeq,
				LightingHour = lightingHour,
				LightingHold = lightingHold
			};
			if (Company.Current != null)
			{
				message.CompanyId = Company.Current.Id;
				message.Money = Company.Current.Money;
			}
			MpLog.Dbg($"Host broadcasting TimeSync: TimeScale={message.TimeScale}, ForcedPause={message.ForcedPause}");
			Net.Broadcast(MpJson.Serialize(message));
		}
	}

	public static int NetSafeActorPlayerId()
	{
		try
		{
			return MpOpContext.ActorPlayerId;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModEntry.NetSafeActorPlayerId", swallowed);
			return 0;
		}
	}

	/// <summary>Убирает сетевой суффикс сетевой копии («_net», «_net2», «_net_638…») перед
	/// расширением, оставляя имя слота хоста. Форматы — FreeNetworkCopyName (SaveSync.Receive).</summary>
	private static string StripNetworkSuffix(string fileName)
	{
		try
		{
			string extension = Path.GetExtension(fileName);
			string stem = Path.GetFileNameWithoutExtension(fileName);
			int markerAt = stem.LastIndexOf("_net", StringComparison.Ordinal);
			if (markerAt > 0 && IsNetworkTail(stem.Substring(markerAt + 4)))
			{
				return stem.Substring(0, markerAt) + extension;
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModEntry.StripNetworkSuffix", swallowed);
		}
		return fileName;
	}

	private static bool IsNetworkTail(string tail)
	{
		if (tail.Length == 0)
		{
			return true;
		}
		int digitsStart = tail[0] == '_' ? 1 : 0;
		if (digitsStart >= tail.Length)
		{
			return false;
		}
		for (int i = digitsStart; i < tail.Length; i++)
		{
			if (!char.IsDigit(tail[i]))
			{
				return false;
			}
		}
		return true;
	}

	private void CleanupTempNetSave()
	{
		try
		{
			string pendingNetSavePath = MultiplayerState.PendingNetSavePath;
			if (string.IsNullOrEmpty(pendingNetSavePath))
			{
				return;
			}
			MultiplayerState.PendingNetSavePath = null;
			string fileName = Path.GetFileName(pendingNetSavePath);
			if (fileName.Contains("_net") && File.Exists(pendingNetSavePath))
			{
				try
				{
					// сетевой маркер — только суффикс «_net»/«_netN»/«_net_<ticks>» перед
					// расширением: Replace("_net","") вырезал подстроку по всему имени
					// (слот «my_net_world_net3» превращался в «myworld»), и кэш с overwrite:true
					// мог затереть посторонний сейв, а точное сравнение имён в Offer ломало реконнект
					string path = StripNetworkSuffix(MultiplayerState.CachedSaveFilename ?? fileName);
					string cachePath = Path.Combine(SaveManager.SavesDirectory, Path.GetFileName(path));
					if (MultiplayerState.ClientCacheEnabled && (!File.Exists(cachePath) || MultiplayerState.CachedSaveWorldSeq > 0))
					{
						File.Copy(pendingNetSavePath, cachePath, overwrite: true);
						MultiplayerState.CachedSaveFilename = Path.GetFileName(cachePath);
						MpLog.Info(
							$"SAVE-CLEANUP: кэш-копия сохранена для мгновенного реконнекта ({Path.GetFileName(cachePath)}, "
								+ $"worldSeq={MultiplayerState.CachedSaveWorldSeq})");
					}
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"SAVE-CLEANUP cache keep failed: {ex.Message}");
				}
				File.Delete(pendingNetSavePath);
				MpLog.Info($"SAVE-CLEANUP: временный сетевой сейв удалён ({fileName})");
			}
			if (fileName.Contains("_net"))
			{
				// маркер снимаем и когда файла уже нет: запись в mp_pending_net.txt
				// иначе доживала бы до SweepStale на следующем старте процесса
				NetCopyMarker.Remove(fileName);
			}
			else
			{
				// имя без «_net» текущим кодом недостижимо (FreeNetworkCopyName всегда
				// добавляет маркер), но при регрессе путь мог указывать на чужой сейв:
				// удалять чужой файл хуже, чем сирота (SweepStale такие файлы тоже не
				// трогает), поэтому не молчим, а фиксируем оставленный файл в логе
				MpLog.Info($"SAVE-CLEANUP: имя без маркера «_net» — файл оставлен без удаления ({fileName})");
			}
			try
			{
				string metaPath = $"{pendingNetSavePath}.mpmeta.json";
				if (fileName.Contains("_net") && File.Exists(metaPath))
				{
					File.Delete(metaPath);
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"ModEntry.CleanupTempNetSave failed: {ex.Message}");
			}
			MultiplayerState.LastMpSaveFilename = null;
			MultiplayerState.LastMpSaveHash = null;
		}
		catch (Exception ex)
		{
			MpLog.Error($"CleanupTempNetSave failed: {ex.Message}");
		}
	}

	private static void TickTimed(string name, Action action)
	{
		var stopwatch = Stopwatch.StartNew();
		try
		{
			action();
		}
		finally
		{
			stopwatch.Stop();
			if (stopwatch.ElapsedMilliseconds > 100)
			{
				// замер, а не ошибка мода: Error забивал «последние ошибки» диагностики
				MpLog.Info($"TICK SLOW: {name} {stopwatch.ElapsedMilliseconds}ms");
			}
		}
	}

	private void FreezeWatchdog()
	{
		// кадры загрузки мира — не фризы мода: игра создаёт/читает мир десятки секунд
		if (SaveManager.LoadingMetadata != null)
		{
			_lastFrameAt = 0f;
			return;
		}
		float now = Time.unscaledTime;
		if (_lastFrameAt > 0f)
		{
			float freezeMs = (now - _lastFrameAt) * 1000f;
			if (freezeMs > 500f && now - _lastFreezeLogAt > 5f)
			{
				_lastFreezeLogAt = now;
				int gen0 = GC.CollectionCount(0);
				int gen1 = GC.CollectionCount(1);
				int gen2 = GC.CollectionCount(2);
				string gcLine = (gen0 != _gc0 || gen1 != _gc1 || gen2 != _gc2)
					? $"GC during frame! gen0:{gen0 - _gc0} gen1:{gen1 - _gc1} gen2:{gen2 - _gc2} "
						+ $"heap={GC.GetTotalMemory(forceFullCollection: false) / 1048576}MB"
					: $"no-GC (gen0/1/2 deltas 0), heap={GC.GetTotalMemory(forceFullCollection: false) / 1048576}MB";
				string stateLine =
					$"posPending={NetSession.PositionInbox?.Count ?? 0} deferredPending={_deferredConfirmations.Count} "
						+ $"registryWaiting={_dependencyRegistry?.WaitingCount ?? 0} cargoBacklog={_conveyorSync.BacklogCount} "
						+ $"loadingNetSave={SaveSync.LoadingNetSave} state={SessionController.State}";
				// замер, а не ошибка мода: Error забивал «последние ошибки» диагностики
				MpLog.Info(
					$"FRAME FREEZE {(int)freezeMs}ms (deferPass={_deferredLastPassMs:0}ms maxOp={_deferredMaxOpMs:0}ms "
						+ $"pumpMax={_hostPumpMaxMs:0}ms) | {gcLine} | {stateLine}");
			}
		}
		_lastFrameAt = now;
		_gc0 = GC.CollectionCount(0);
		_gc1 = GC.CollectionCount(1);
		_gc2 = GC.CollectionCount(2);
	}

	protected override void Deinitialize()
	{
		if (_quitHooksReady)
		{
			Application.wantsToQuit -= OnApplicationWantsToQuit;
			_quitHooksReady = false;
		}
		SteamLobby.NoteWorldCopy(false);
		// чистый выход хоста = НЕ краш: хвост журнала после последнего
		// сейва умирает вместе с несохранённым миром («выйти без сохранения»
		// раньше воспроизводил хвост при следующей загрузке).
		// При краше Deinitialize не вызывается — журнал цел для реплея
		if (SessionController.Role == SessionRole.Host && MultiplayerState.LastSavedWorldSeq > 0)
		{
			try
			{
				OpJournal.TruncateTo(MultiplayerState.LastSavedWorldSeq);
			}
			catch (Exception exTrunc)
			{
				MpLog.Dbg($"OpJournal clean-exit truncate: {exTrunc.Message}");
			}
		}
		// чистое выключение журнала: OpJournal.Stop очищает файл — несохранённый
		// хвост умирает вместе с миром (fix F2), краш-реплею дописывать нечего;
		// TruncateTo выше — избыточный belt-and-suspenders, хвост убивает Stop
		ShutdownStep(OpJournal.Stop);
		try
		{
			OwnershipPolicy.ResetAll();
			TrackBuildSync.ResetSessionState();
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModEntry.Deinitialize", swallowed);
		}
		try
		{
			ResetFleetResyncState();
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModEntry.Deinitialize: ResetFleetResyncState", swallowed);
		}
		try
		{
			_vehicleSync?.Reset();
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModEntry.Deinitialize: _vehicleSync.Reset", swallowed);
		}
		// осиротевший объявитель мировой копии (BeginHosting создал Discovery здесь):
		// слот-стоппер гасит его только при следующем Start (постройка меню), до тех пор
		// он бродкастил бы мёртвую сессию в LAN; Stop идемпотентен и сам снимает слот
		try
		{
			MainMenuEntry.Discovery?.Stop();
			MainMenuEntry.Discovery = null;
		}
		catch (Exception exDisc)
		{
			MpLog.Dbg($"ModEntry.Deinitialize: Discovery.Stop failed: {exDisc.Message}");
		}
		ShutdownStep(SteamLobby.ReleaseListeners);
		ShutdownStep(AbandonJoin);
		ShutdownStaticSubsystems(keepSteam: NetSaveReload);
		UnsubscribeGameEvents();
		ShutdownStep(_conveyorSync.ClearHost);
		ShutdownStep(_conveyorSync.ClearClient);
		try
		{
			NetSession.CommandSent -= PendingCommands.OnSent;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ModEntry.Deinitialize failed: {ex.Message}");
		}
		ShutdownStep(_buildPreview.Dispose);
		_instance = null;
		ShutdownStep(TerrainSync.Detach);
		ShutdownStep(_cursorSync.Dispose);
		try
		{
			_saveSync?.Stop();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ModEntry.Deinitialize: _saveSync.Stop failed: {ex.Message}");
		}
		StopNetUnlessReloading();
		if (SessionController.Role == SessionRole.Host)
		{
			PersistResumeSlot();
		}
		Net = null;
		ClearRegistries(endSession: !NetSaveReload);
		var harmony = _harmony;
		if (harmony != null)
		{
			harmony.UnpatchAll(HarmonyId);
		}
	}

	// Перезагрузка мира по сетевому сейву: гость переподключился к вернувшемуся хосту и грузит
	// мир заново. Для старой копии это не выход из сессии — готовность новому миру объявит
	// AnnounceClientReady (как копия меню на переходе меню→игра). Без этой оговорки разбор копии
	// гасил сеть и сбрасывал роль в Solo ровно на переходе: гость оставался один в загруженной
	// копии мира, хост видел «connection closed by peer» (прогон стенда 20261203-013752)
	private static bool NetSaveReload => SessionController.Role == SessionRole.Client
		&& (SessionController.State == SessionState.ReceivingCheckpoint || SessionController.State == SessionState.LoadingWorld);

	// Флаги незавершённого входа гасятся только вне перезагрузки по сетевому сейву: отменённый
	// здесь вход новый мир уже не завершил бы
	private static void AbandonJoin()
	{
		if (NetSaveReload)
		{
			MpLog.Info("WORLD-DEINIT: клиент грузит сетевой сейв переподключения — сеть, роль и билет НЕ останавливаю");
			return;
		}
		MultiplayerState.JoinAttemptId = null;
		MultiplayerState.JoinCancelled = true;
	}

	private static void StopNetUnlessReloading()
	{
		if (NetSaveReload)
		{
			return;
		}
		Net?.Stop();
	}

	// Статические подсистемы мода: сброс по шагам, сбой одной не рушит остальные. keepSteam —
	// перезагрузка по сетевому сейву: билет и его слушатель остаются, пока жива сессия (иначе
	// хост получает «билет отозван владельцем»)
	private static void ShutdownStaticSubsystems(bool keepSteam)
	{
		if (!keepSteam)
		{
			ShutdownStep(SteamIdentity.Shutdown);
			ShutdownStep(SteamAuth.Shutdown);
		}
		ShutdownStep(SteamIdentityRegistry.Clear);
		ShutdownStep(ProductionSync.ClearDeferredStorageEntries);
		ShutdownStep(WorldStateSync.Reset);
		ShutdownStep(StatsSync.ResetCache);
		ShutdownStep(TaskStateSync.ResetCache);
		ShutdownStep(StaleGuard.Reset);
		ShutdownStep(ModeMigration.Reset);
		ShutdownStep(Chronicle.Reset);
		ShutdownStep(MoneySync.Deinitialize);
		ShutdownStep(WorldRecovery.Reset);
		// Объекты с DontDestroyOnLoad переживают выгрузку мира. Полный демонтаж шёл только
		// через LeaveSession и HandleHostDisconnected, а выход через игровое меню
		// (Esc → «Главное меню», Reload game, кик испорченного мира) оставлял канвас
		// миникарты и служебные объекты в главном меню и во всех следующих мирах
		ShutdownStep(MapOverlayController.Shutdown);
		ShutdownStep(SessionHud.Remove);
		ShutdownStep(PresenceMarkers.Shutdown);
		ShutdownStep(ActionIndicators.Shutdown);
		// история чата и позиции курсоров — та же статика копии: чистый разбор сессии чистил
		// их только у выхода через кнопки мода
		ShutdownStep(ChatLog.Clear);
		ShutdownStep(CursorSync.ForgetPositions);
		ShutdownStep(RemoteCursorOverlay.ReleaseTextures);
	}

	// Реестры сессии: последний шаг выхода, мир уже закрыт. endSession = false — реестры этой
	// копии чистятся, а сессия продолжается в новом мире (перезагрузка по сетевому сейву)
	private static void ClearRegistries(bool endSession)
	{
		CityIdMap.Reset();
		// список игроков хоста раньше не очищался: пиры закрытой сессии (peer 4, 5) оставались в нём и в
		// новом мире получали рассылки раз в секунду («SendToPeerKey: unknown peer 5», более тысячи строк)
		PlayerRegistry.Clear();
		HostPeerRegistry.Clear();
		CompanyRegistry.Clear();
		CompanyClient.Reset();
		EconomyRouter.Clear();
		CompanyResearch.Clear();
		CompanyRegions.Clear();
		RouteOwnership.Clear();
		// Эти реестры живут в статике копии и не сбрасываются вместе с WorldExtension:
		// при выходе хоста в меню/загрузке другого мира без данных мира (New Game,
		// старый сейв) старые контракты и купленные места месторождений переживали
		// смену мира. LeaveSession/HandleHostDisconnected чистят их отдельно, но путь
		// через игровое меню туда не заходил.
		DepositClaims.Clear();
		ContractRegistry.Clear();
		ContractSync.ResetNotifier();
		ContractBadges.Clear();
		if (endSession)
		{
			SessionController.ResetToSolo("game closed");
		}
	}

	// Шаг завершения не должен сорвать остальные: исключение только логируется.
	private static void ShutdownStep(Action step)
	{
		try
		{
			step();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ModEntry.ShutdownStep: step failed: {ex.Message}");
		}
	}

	// Зеркало SubscribeGameEvents.
	private void UnsubscribeGameEvents()
	{
		if (LazyManager<TimeManager>.IsInitialized)
		{
			var timeManager = LazyManager<TimeManager>.Current;
			if (_timeScaleHandler != null)
			{
				timeManager.TimeScaleChanged -= _timeScaleHandler;
			}
			if (_pausedHandler != null)
			{
				timeManager.PausedChanged -= _pausedHandler;
			}
		}
		if (_buildingRemovedHandler != null && LazyManager<BuildingManager>.IsInitialized)
		{
			LazyManager<BuildingManager>.Current.BuildingRemoved -= _buildingRemovedHandler;
		}
		if (_buildingBuiltHandler != null && LazyManager<BuildingManager>.IsInitialized)
		{
			LazyManager<BuildingManager>.Current.BuildingBuilt -= _buildingBuiltHandler;
		}
		if (_researchHandler != null && LazyManager<ResearchManager>.IsInitialized)
		{
			LazyManager<ResearchManager>.Current.ResearchCompleted -= _researchHandler;
		}
		if (_vehicleChangedHandler != null && LazyManager<VehicleManager>.IsInitialized)
		{
			LazyManager<VehicleManager>.Current.Changed -= _vehicleChangedHandler;
		}
		if (LazyManager<VehicleRouteManager>.IsInitialized)
		{
			var routeManager = LazyManager<VehicleRouteManager>.Current;
			if (_routeCreatedHandler != null)
			{
				routeManager.RouteCreated -= _routeCreatedHandler;
			}
			if (_routeRemovedHandler != null)
			{
				routeManager.RouteRemoved -= _routeRemovedHandler;
			}
			if (_routeChangedHandler != null)
			{
				routeManager.RouteChanged -= _routeChangedHandler;
			}
			if (_routeSetHandler != null)
			{
				routeManager.RouteSet -= _routeSetHandler;
			}
		}
	}
}
