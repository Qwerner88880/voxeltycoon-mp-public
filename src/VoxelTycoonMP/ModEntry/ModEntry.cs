using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using VoxelTycoon.Game.UI.ModernUI;
using VoxelTycoon.Modding;
using VoxelTycoon.UI;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Ядро: объявление класса, вложенные типы, таблица патчей и состояние, нужное НЕСКОЛЬКИМ разделам.
// Поля, которыми пользуется один раздел, объявлены в начале его файла (ModEntry.Hosting.cs и т.д.):
// перенос делает tools/localize_fields.py.
public partial class ModEntry : Mod
{
	public enum ClientIntentDecision
	{
		RunOriginal,
		Block,
		SendIntent
	}

	public static NetSession Net;

	private static SaveSync _saveSync;

	private const string HarmonyId = "voxeltycoonmp.poc";

	private Harmony _harmony;

	private readonly ReconnectDriver _reconnect = new();

	private bool _toolbarButtonAdded;

	private readonly CursorSync _cursorSync = new();

	private readonly DemolitionSync _demolitionSync = new();

	private readonly VehicleSync _vehicleSync = new();

	private readonly ProductionSync _productionSync = new();

	private readonly BuildPreviewSync _buildPreview = new();

	private readonly ConveyorSync _conveyorSync = new();

	private readonly TerrainSync _terrainSync = new();

	private static ModEntry _instance;

	/// <summary>Пауза ожидания отключившегося игрока — для UI-сигнатур (кнопка
	/// «продолжить без игрока» в PlayersWindow должна перестраивать окно).</summary>
	internal static bool PausedForDisconnect => _instance != null && _instance._disconnectPause.IsActive;

	private readonly JoinPause _joinPause = new();

	private readonly DisconnectPause _disconnectPause = new();

	private GuestCatchUp _guestCatchUpOrNull;

	private GuestCatchUp _guestCatchUp => _guestCatchUpOrNull ??= new GuestCatchUp(_productionSync, _conveyorSync,
		_knownRouteIds, _joinPause, _disconnectPause)
		.Bind(() => _liveTest.Script, FlushJoinGateBuffer, BroadcastPartyState);

	private LiveTestWorld _liveTestOrNull;

	private LiveTestWorld _liveTest => _liveTestOrNull ??= new LiveTestWorld(_reconnect);

	private HealthLog _healthLogOrNull;

	private HealthLog _healthLog => _healthLogOrNull ??= new HealthLog(_vehicleSync);

	private MultiplayerUiTick _uiTickOrNull;

	private MultiplayerUiTick _uiTick => _uiTickOrNull ??= new MultiplayerUiTick(roster => _cursorSync.AppendPlayerAttempts(roster),
		TryConvergedClientCacheSave);

	private readonly CargoBinaryBridge _cargoBridge = new();

	private FrameWatch _frameWatchOrNull;

	private FrameWatch _frameWatch => _frameWatchOrNull ??= new FrameWatch(() => _updatesSeen, _dependencyWaits,
		_conveyorSync);

	private RouteEvents _routeEventsOrNull;

	private RouteEvents _routeEvents => _routeEventsOrNull ??= new RouteEvents(_knownRouteIds);

	internal static bool IsRunning => _instance != null;

	internal static bool _sessionClosedByHost;

	private readonly HashSet<int> _knownRouteIds = new();

	internal static float _hostPumpMaxMs;

	internal static float _lastPosHealthLogAt;

	internal static int _hcG0;

	internal static int _hcG1;

	internal static int _hcG2;

	// кадры окна HOST HEALTH (FPS хоста ограничивает частоту отправки позиций:
	// UpdateHost зовётся раз в кадр) и прошлая отметка счётчика пакетов позиций
	internal static int _hostHealthFrames;

	internal static long _hcPosQueuedLast;

	internal static int _hostPumpMaxBatch;

	internal static float _lastHostHealthLogAt;


	internal static int _resyncRequestSeq;

	private readonly RemoteBuild _remoteBuild = new();

	// служебные типы World-полосы, не являющиеся подтверждениями мира
	private static bool IsServiceWorldType(MsgType t)
	{
		// ack-кадры НЕсут текущий WorldSeq хоста — сразу после джойна
		// он равен S, и граница входа молча ДРОПАЛА отказы/needs-refresh/join-gate:
		// игрок не видел причину, ретрай needs-refresh не случался. Подтверждения
		// мира (BuildConfirmed и пр.) дропаются границей как раньше — они в сейве.
		return t is MsgType.DependencyStatus
			or MsgType.DependencyQuery
			or MsgType.OperationSummary
			or MsgType.VersionSync
			or MsgType.PermissionSync
			or MsgType.PartyRules
			or MsgType.OperationResult
			or MsgType.ActionDenied;
	}

	public static readonly List<Type> AppliedPatches = new();

	public static readonly Type[] PatchClasses = new Type[]
	{
		typeof(Building_Remove_Patch),
		typeof(Conveyor_Remove_Patch),
		typeof(Vehicle_ExplodeUnits_Patch),
		typeof(Vehicle_Wreck_Patch),
		typeof(Car_Spawn_Patch),
		typeof(Train_Spawn_Patch),
		typeof(VehicleStationDestination_Read_Patch),
		typeof(VehicleDepotDestination_Read_Patch),
		typeof(TowToDepotTool_OnPicked_Patch),
		typeof(SendToDepotTool_OnPicked_Patch),
		typeof(VehicleDepotHelper_TrySendToNearestDepot_Patch),
		typeof(VehicleWindowHeaderView_TryCancelGoHome_Patch),
		typeof(VehicleWindowHeaderView_SkipTask_Patch),
		typeof(VehicleWindowHeaderView_ToggleFlip_Patch),
		typeof(VehicleWindowHeaderView_ToggleIgnoreSignals_Patch),
		typeof(VehicleWindowHeaderView_Remove_Patch),
		typeof(FleetWindowPageFooter_CancelSendToDepot_Patch),
		typeof(FleetWindowPageFooter_CancelReleaseVehicles_Patch),
		typeof(VehicleWearServiceIntervalPickerContent_SetFrequency_Patch),
		// VehicleWindow_ReadOnly_Patch удалён — окно чужой машины закрывает
		// VehicleWindow_Initialize_Patch (Prefix-запрет), Postfix был недостижим
		typeof(DepotWindowContent_ReadOnly_Patch),
		typeof(FleetWindowPage_OwnFilter_Patch),
		typeof(StationWindow_ReadOnly_Patch),
		typeof(WarehouseWindow_ReadOnly_Patch),
		typeof(MineWindow_ReadOnly_Patch),
		// DeviceWindow_ReadOnly_Patch удалён — у DeviceWindow нет переименования
		// (MakeTextEditable), DisableRenameEditing был гарантированным no-op
		typeof(LabWindow_ReadOnly_Patch),
		typeof(DepotWindow_ReadOnly_Patch),
		typeof(VehicleRoutePickerItem_OwnFilter_Patch),
		typeof(VehicleRouteFilterPickerItem_OwnFilter_Patch),
		typeof(BuilderTool_BuildGhost_Patch),
		typeof(BuilderTool_OnBuildingGhost_Patch),
		typeof(BuilderTool_RemoveObstacles_Patch),
		typeof(BuilderTool_OnUpdate_Patch),
		typeof(WorldManager_FlattenHeight_Patch),
#if !GAME_089
		typeof(WorldManager_DrainWater_Patch),
		typeof(WorldManager_FillWater_Patch),
		typeof(WorldManager_MarkTunnelWaterDirty_Patch),
		typeof(WorldManager_SolidifyLava_Patch),
		typeof(WaterFillSimulation_ClientSkip_Patch),
		typeof(LavaCoolingSimulation_ClientSkip_Patch),
#endif
		typeof(TimeManager_SetTimeScale_Patch),
#if !GAME_089
		typeof(LightingManager_SetTimeOfDay_Patch),
		typeof(LightingManager_HoldTime_Patch),
#endif
		typeof(TimeManager_SetForcedPause_Patch),
		typeof(City_Grow_Patch),
		typeof(RoadBuilderTool_BuildGhosts_Patch),
		typeof(RailBuilderTool_BuildGhosts_Patch),
		typeof(ConveyorBuilderTool_BuildGhosts_Patch),
		typeof(PipeBuilderTool_BuildGhosts_Patch),
		typeof(VehicleRoute_SetName_Patch),
		typeof(Vehicle_SetNameCanonical_Patch),
		typeof(Vehicle_GetNameLocalized_Patch),
		typeof(VehicleRoute_SetNameCanonical_Patch),
		typeof(VehicleRoute_GetNameLocalized_Patch),
		typeof(VehicleDestinationLocationManager_CreateLocationStation_Patch),
		typeof(VehicleDestinationLocationManager_CreateLocationDepot_Patch),
		typeof(VehicleDestinationLocationManager_Resurrect_Patch),
		typeof(VehicleDepot_SetLocation_Patch),
		typeof(VehicleStation_SetLocation_Patch),
		typeof(Vehicle_OnUpdate_Patch),
		typeof(VehicleManager_Register_Patch),
		typeof(VehicleManager_Unregister_Patch),
		typeof(TrackUnit_Attach_Patch),
		typeof(TrackUnit_Detach_Patch),
		typeof(BuyVehicleWindow_DoPrimaryAction_Patch),
		typeof(VehicleEditorWindow_Complete_Patch),
		typeof(VehicleDepot_Update_Patch),
		typeof(VehicleDepot_AddVehicle_Patch),
		typeof(VehicleDepot_RemoveVehicle_Patch),
		typeof(VehicleDepot_ReleaseVehicleInternal_Patch),
		typeof(VehicleExtensions_SetIsEnabled_Patch),
		typeof(TrackUnitManager_Read_Patch),
		typeof(Device_Update_Patch),
		typeof(ConveyorCargoManager_Spawn_Patch),
		typeof(ConveyorCargoManager_Despawn_Patch),
		typeof(ConveyorCargoManager_Read_Patch),
		typeof(BuildingManager_Read_Patch),
		typeof(ObjectRemoverTool_OnUpdate_Patch),
		typeof(RoadRemoverHandler_TryRemoveImmediately_Patch),
		typeof(RailRemoverHandler_TryRemoveImmediately_Patch),
		typeof(ConveyorRemoverHandler_TryRemoveImmediately_Patch),
		typeof(VehicleSchedule_AddTask_Patch),
		typeof(VehicleSchedule_RemoveTask_Patch),
		typeof(VehicleSchedule_MoveTask_Patch),
		typeof(VehicleSchedule_Clean_Patch),
		typeof(VehicleSchedule_TraverseOrder_Patch),
		typeof(RailSignal_Build_Patch),
		typeof(RailSignal_Remove_Patch),
		typeof(RouteView_Unlink_Patch),
		typeof(Lab_SetResearch_Patch),
		typeof(RegionManager_UnlockRegion_Patch),
		typeof(RegionDetails_Unlock_Patch),
		typeof(RegionDetails_UnlockButton_Patch),
		typeof(WorldManager_LowerHeight_Patch),
		typeof(WorldManager_RaiseHeight_Patch),
		typeof(ToolHelper_Execute_Patch),
		typeof(Rail_SetElectrificationMode_Patch),
		typeof(Rail_SetElectrificationMode_Patch.RailElectrificationTool_OnUpdate_Patch),
		typeof(RailSignal_InvalidateState_Patch),
		typeof(Wire_Apply_Patch),
		typeof(CompanyManager_CurrentCompany_Patch),
		typeof(VehicleWindow_OwnerBadge_Patch),
		typeof(DepotWindow_OwnerBadge_Patch),
		typeof(DepotWindow_OwnerBadge_Bind_Patch),
		typeof(BuildingWindows_OwnerBadge_Patch.MineWindow_OwnerBadge_Patch),
		typeof(BuildingWindows_OwnerBadge_Patch.MineWindow_OwnerBadge_Bind_Patch),
		typeof(BuildingWindows_OwnerBadge_Patch.DeviceWindow_OwnerBadge_Patch),
		typeof(BuildingWindows_OwnerBadge_Patch.DeviceWindow_OwnerBadge_Bind_Patch),
		typeof(BuildingWindows_OwnerBadge_Patch.WarehouseWindow_OwnerBadge_Patch),
		typeof(BuildingWindows_OwnerBadge_Patch.WarehouseWindow_OwnerBadge_Bind_Patch),
		typeof(BuildingWindows_OwnerBadge_Patch.LabWindow_OwnerBadge_Patch),
		typeof(BuildingWindows_OwnerBadge_Patch.LabWindow_OwnerBadge_Bind_Patch),
		typeof(StationWindow_OwnerBadge_Patch),
		typeof(StationWindow_OwnerBadge_Bind_Patch),
		typeof(AuthorBadge_Patch.DepotWindow_AuthorBadge_Patch),
		typeof(AuthorBadge_Patch.DepotWindow_AuthorBadge_Bind_Patch),
		typeof(AuthorBadge_Patch.StationWindow_AuthorBadge_Patch),
		typeof(AuthorBadge_Patch.StationWindow_AuthorBadge_Bind_Patch),
		typeof(AuthorBadge_Patch.MineWindow_AuthorBadge_Patch),
		typeof(AuthorBadge_Patch.MineWindow_AuthorBadge_Bind_Patch),
		typeof(AuthorBadge_Patch.DeviceWindow_AuthorBadge_Patch),
		typeof(AuthorBadge_Patch.DeviceWindow_AuthorBadge_Bind_Patch),
		typeof(AuthorBadge_Patch.WarehouseWindow_AuthorBadge_Patch),
		typeof(AuthorBadge_Patch.WarehouseWindow_AuthorBadge_Bind_Patch),
		typeof(AuthorBadge_Patch.LabWindow_AuthorBadge_Patch),
		typeof(AuthorBadge_Patch.LabWindow_AuthorBadge_Bind_Patch),
		typeof(Store_TryAcceptTransaction_Patch),
		typeof(VirtualCargoStorage_TryAcceptTransaction_Patch),
		typeof(VehicleDepot_SellVehicle_Patch),
		// VehicleMaintenance_TryDoMaintenance_Patch удалён — слит с VehicleMaintenanceManager_TryDoMaintenance_Patch
		// (гейт и ScopedCompany одним Prefix, по образцу VehicleDepot_SellVehicle_Patch)
		typeof(ConveyorFlipperTool_FlipAll_Patch),
		typeof(FlattenTool_OnUpdate_Patch),
		typeof(TNT_Explode_Patch),
#if !GAME_089
		typeof(TNTTool_Detonate_Patch),
#endif
		typeof(TNTTool_RadiusLimit_Patch),
#if !GAME_089
		typeof(TNT_EjectaDeposit_Patch),
#endif
		typeof(Mine_Update_Patch),
		typeof(Lab_Update_Patch),
		typeof(StorageNetworkManager_Move_Patch),
		typeof(ConveyorFilter_Update_Patch),
		typeof(City_OnUpdate_Patch),
		typeof(EditVehicleWindow_DoPrimaryAction_Patch),
		typeof(DepotWindow_CopyVehicle_Patch),
		typeof(UnitsTask_SetTargetUnitIndexes_Patch),
		typeof(TransferTask_LoadMode_Patch),
		typeof(TransferTask_UnloadMode_Patch),
		typeof(WaitTask_Delay_Patch),
		typeof(RefitTask_Item_Patch),
		typeof(VehicleStationTask_Behavior_Patch),
		typeof(VehicleStationTask_AddSubTask_Patch),
		typeof(VehicleStationTask_MoveSubTask_Patch),
		typeof(VehicleStationTask_RemoveSubTask_Patch),
		typeof(VehicleDepotTask_Behavior_Patch),
		typeof(VehicleSchedule_CurrentTask_Setter_Patch),
		typeof(VehicleStationTask_CurrentSubTask_Setter_Patch),
		typeof(TransferTask_State_Setter_Patch),
		typeof(VehicleMaintenanceManager_TryDoMaintenance_Patch),
		typeof(SaveManager_Save_Patch),
		typeof(TimeControls_SetTimeScale_Patch),
		typeof(WorldManager_Write_Trim_Patch),
		typeof(CoverManager_Write_Trim_Patch),
		typeof(SaveManager_Autosave_Patch),
		typeof(SettingsWindow_InitializeFrame_Patch),
		typeof(SaveManager_StartNewGame_Patch),
		typeof(SaveManager_Load_Patch),
		typeof(Helper_GoToMainMenu_Patch),
		typeof(Helper_Quit_Patch),
		typeof(SettingsWindow_OnUpdate_Patch),
		typeof(SettingsWindow_OnClose_Patch),
		typeof(SettingsWindow_ReloadGame_Patch),
		typeof(MainMenuLoadedPackTracker_Patch),
#if GAME_089
		typeof(InGameMenuPopup_AddItems_Patch),
#else
		typeof(InGameMenuFrame_InitializeFrame_Patch),
#endif
		// MainMenuFrame_Update_Patch — логика меню-сессии: игровой Harmony не живёт в сцене
		// меню (032-F1), обновление пункта реконнекта зовётся из MainMenuEntry.OnUpdate
		typeof(UIManager_SetTool_Patch),
		typeof(Company_Borrow_Patch),
		typeof(Company_Repay_Patch),
		typeof(VehicleWindow_Initialize_Patch),
		typeof(Window_ShowOrHighlight_Patch),
		typeof(VehicleReplacementRecipe_Replace_Patch),
		typeof(Lab_InvalidateState_Patch),
		typeof(ResearchManager_CompleteDay_Patch),
		typeof(ResearchManager_GetCompletedDays_Patch),
		typeof(ResearchManager_GetProgress_Patch),
		typeof(ResearchManager_GetRemainingDays_Patch),
		typeof(ResearchManager_Complete_Patch),
		typeof(ResearchManager_IsCompleted_Separate_Patch),
		typeof(Device_SetRecipe_Patch),
		typeof(Device_SetIsEnabled_Patch),
		typeof(Device_SwapConnections_Patch),
		typeof(ConveyorConnector_Filter_Patch),
		typeof(ConveyorFilter_Filter_Patch),
		typeof(Mine_SetIsEnabled_Patch),
		typeof(Lab_SetIsEnabled_Patch),
		typeof(StorageHelper_Set_Patch),
		typeof(ResearchHelper_IsUnlocked_Patch),
		typeof(Research_GetLockedParentResearches_Patch),
		typeof(StorageNetworkManager_RegisterNode_Patch),
		typeof(StorageNetworkManager_RegisterStorage_Patch),
		typeof(VehicleStation_Start_Patch),
		typeof(RoadBuilderTool_OnUpdate_Preview_Patch),
		typeof(RailBuilderTool_OnUpdate_Preview_Patch),
		typeof(ConveyorBuilderTool_OnUpdate_Preview_Patch),
		typeof(PipeBuilderTool_OnUpdate_Preview_Patch),
		typeof(ConveyorConnector_GetConnectedNodes_Patch),
		typeof(MineWindow_Prepare_Patch),
		typeof(MineWindow_ShowUnique_Patch),
		typeof(CityWindowOverviewTabGrowthCard_Fund_Patch),
		typeof(StoreWindowOverviewTabFooter_DoAction_Patch),
		typeof(StorageNetworkManager_SetIsEnabled_Patch),
		typeof(MineWindowOverviewTab_Update_Patch),
		typeof(MineWindowOverviewTab_OnSelect_Patch),
		typeof(CityRoadSpawner_SpawnRoad_Patch),
		typeof(Car_InvalidateAllowedVelocity_Patch),
		typeof(CityWindow_StatsRequest_Patch),
		typeof(LabWindow_StatsRequest_Patch),
		typeof(LabWindowOverviewTabHeader_Invalidate_Patch),
		typeof(WarehouseWindow_StatsRequest_Patch),
		typeof(MineWindow_StatsRequest_Patch),
		typeof(DeviceWindow_StatsRequest_Patch),
		typeof(CompanyWindow_UpgradeHeadquarters_Patch),
		typeof(Headquarters_Upgrade_Patch),
		typeof(Headquarters_OnBuiltOrRestored_Patch),
		typeof(Headquarters_OnRemoved_Patch),
		typeof(Headquarters_Update_Patch),
		typeof(CityDemand_Price_Patch),
		typeof(VehicleMaintenanceManager_TryGetMaintenanceInfo_Patch),
		typeof(MaintenanceInfoCollection_ReservedMoney_Patch),
		typeof(VehicleDepotHelper_GetNearestDepot_Patch),
		typeof(VehicleReplacementManager_TryGetRecipe_Patch),
		typeof(CompanyHelper_GetCarCount_Patch),
		typeof(CompanyHelper_GetTrainCount_Patch),
		typeof(ReplacementPickReplacee_GetConsists_Patch),
		typeof(ReplacementPickRoutes_FillItems_Patch),
		typeof(NotificationManager_Push_Owner_Patch),
		typeof(VehicleMaintenanceManager_ExcessiveWear_Owner_Patch),
		typeof(Company_ShowNotification_Owner_Patch),
		typeof(Company_UpdateBankruptcy_Patch),
		typeof(HeadquartersIndicator_InvalidateContent_Patch),
		typeof(LabIndicator_InvalidateContent_Patch),
#if !GAME_089
		typeof(HeadquartersIndicator_WorldMap_Patch),
		typeof(LabIndicator_WorldMap_Patch),
#endif
		typeof(VehicleReplacementManager_SetMoneyThreshold_Patch),
		typeof(VehicleReplacementManager_Create_Patch),
		typeof(VehicleReplacementManager_IsPendingReplace_Patch),
		typeof(VehicleReplacementManager_GetReplacePrice_Patch),
		typeof(WorldManager_MarkVoxelDirty_MapPatch),
		typeof(WorldManager_SetBuildingList_MapPatch),
		typeof(Deposit_CloseEnough_Patch),
		typeof(BuilderTool_ValidateGhost_Deposit_Patch),
		typeof(BuilderTool_ValidateGhost_Permission_Patch),
		typeof(RailBuilderTool_Validate_Deposit_Patch),
		typeof(RoadBuilderTool_Validate_Deposit_Patch),
#if GAME_089
		typeof(LabelIndicator_OnClick_Deposit_Patch),
#else
		typeof(GameUIHelper_ShowDepositWindow_Patch),
#endif
		typeof(Warehouse_TryAcceptTransaction_Foreign_Patch),
		typeof(ItemStorage_TryAcceptTransaction_Contract_Patch),
		typeof(VehicleDestinationLocationManager_UnregisterVehicleServiced_Patch),
		typeof(VehicleDestinationLocation_SetName_Patch),
		typeof(Lab_SetName_Patch),
		typeof(VehicleWindowHeaderView_Rename_Patch),
		typeof(TrackUnit_SelectPreviousConnection_Patch)
	};

	private float _convergedSaveAt = -1f;

	internal static bool ReplayingJournal;

	private sealed class TouchState
	{
		public readonly Dictionary<string, long> ByKey = new();
	}

	private static readonly SessionData<TouchState> Touch = new();

	// свежесть сущностей по подтверждениям World (ключи как у ObjectVersions). Новый хост
	// нумерует заново: старые метки навсегда запретили бы ReconcileZones сносить лишние здания
	internal static Dictionary<string, long> LastTouchedByWorldSeq => Touch.Current.ByKey;

	internal static void NoteWorldTouched(string key, long worldSeq)
	{
		if (string.IsNullOrEmpty(key) || worldSeq <= 0)
		{
			return;
		}
		if (!LastTouchedByWorldSeq.TryGetValue(key, out long prev) || worldSeq > prev)
		{
			LastTouchedByWorldSeq[key] = worldSeq;
		}
	}

	/// <summary>
	/// «Сторона хоста» для ЗАРЯДОВ денег: живой хост ИЛИ краш-реплей журнала.
	/// Реплей идёт до BeginHosting (Net.IsHost ещё false), и без этого флага
	/// все списания в реплее молча пропускались — инфраструктура после автосейва
	/// восстанавливалась бесплатно. Бродкасты в реплее
	/// по-прежнему гасятся отдельным ReplayingJournal-гвардом.
	/// </summary>
	internal static bool HostApplySide => ReplayingJournal || Net != null && Net.IsActive && Net.IsHost;

	/// <summary>
	/// true = цену операции ещё нужно проверить по балансу (живой хост). Краш-реплей
	/// доверяет журналу: операция уже прошла эту проверку до краха, а баланс сейва
	/// старее заработанного после него дохода — повторная проверка отбрасывала
	/// оплаченные операции (пути, станции, машины, лицензии, финансирование).
	/// </summary>
	internal static bool BalanceChecked => !ReplayingJournal;

	public static VehiclePositionStream VehiclePositions => _instance?._vehicleSync?.Positions;

	internal static SaveSync HostSaveSync => _saveSync;

	internal static BuildPreviewSync BuildPreview => _instance?._buildPreview;

	internal static ProductionSync Production => _instance?._productionSync;

	public static ConveyorSync Conveyor => _instance?._conveyorSync;

	// Сколько секунд прошло с последнего сброса цикла автосейва (или с загрузки мира).
	// Нужно окну «Игроки» для полосы и обратного отсчёта; сам таймер не меняет.
	public static float AutosaveCycleElapsedSeconds
	{
		get
		{
			if (_instance == null || MpMeta.Current.AutosaveMinutes <= 0 || _instance._uiTick.LastAutosaveAt <= 0f)
			{
				return 0f;
			}
			return Math.Max(0f, Time.unscaledTime - _instance._uiTick.LastAutosaveAt);
		}
	}

	private readonly HostAutosave _hostAutosave = new();

	private DependencyWakeups _wakeupsOrNull;

	private DependencyWakeups _wakeups => _wakeupsOrNull ??= new DependencyWakeups(_dependencyWaits, _conveyorSync);

	public static void NotifyOwnersRemovedInstance(List<(string key, int id)> owners)
	{
		try
		{
			_instance?._wakeups.NotifyOwnersRemoved(owners);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ModEntry.NotifyOwnersRemovedInstance: _instance.NotifyOwnersRemoved failed: {ex.Message}");
		}
	}

	// тосты и тост из патчей и окон — одна точка входа
	internal static void NotifyStatic(string message)
	{
		MpToasts.Show(message);
	}

	public static void ShowNotification(string message)
	{
		NotifyStatic(message);
	}

	internal static float _nextActionDeniedToastAt;

	// Тестовый seam (InternalsVisibleTo PatchTest / live fault-injection): вызывается
	// после CreateVehicle + журнальной записи и до остальной части handler-а.
	// Сетевых данных не содержит; в production остаётся null.
	internal static Action AfterVehicleCreated;

	// для обработчиков сообщений, которым нужно состояние живого экземпляра
	internal static CursorSync Cursors => _instance?._cursorSync;

	internal static ReconnectDriver Reconnect => _instance?._reconnect;

	internal static bool IsWaitingForLeaver(string recoveryKey)
	{
		return _instance != null && _instance._disconnectPause.IsWaitingFor(recoveryKey);
	}

	internal static void ResolveLateLeave(int peerKey, string recoveryKey, string playerName)
	{
		_instance?.ResolveLateIntentionalLeave(peerKey, recoveryKey, playerName);
	}

	private void TryApplyPatch(Type patchClass)
	{
		try
		{
			_harmony.CreateClassProcessor(patchClass).Patch();
			AppliedPatches.Add(patchClass);
			MpLog.Dbg($"Patch applied OK: {patchClass.Name}");
		}
		catch (Exception ex)
		{
			MpLog.Error($"Failed to apply patch {patchClass.Name}: {ex}");
		}
	}

	private static void ShowStatus()
	{
		if (Net == null || !Net.IsActive)
		{
			MpToasts.Show(MpStrings.Get("mp_mp_not_active"));
		}
		else
		{
			PlayersWindow.Open();
		}
	}

	private void TryAddToolbarButton()
	{
		var toolbar = Toolbar.Current;
		if (toolbar == null)
		{
			return;
		}
		try
		{
			toolbar.AddButton(FontIcon.Ketizoloto(VoxelTycoon.I.Cloud), MpStrings.Get("mp_network"), new ClickAction(ShowStatus));
			// флаг — только после успеха: упавший AddButton ретраится на следующем кадре (TickOutsideSession)
			_toolbarButtonAdded = true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"Failed to add toolbar button: {ex}");
		}
	}
}
