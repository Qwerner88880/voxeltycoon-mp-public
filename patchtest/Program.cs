using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Deposits;
using VoxelTycoon.Tools;
using VoxelTycoon.Tools.Builder;
using VoxelTycoon.Tools.TrackBuilder;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoon.Tracks.Pipes;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoon.Tracks.Tasks;

namespace PatchTest;

// Статическая проверка целей всех Harmony-патчей мода: типы, методы, свойства и поля,
// к которым мод обращается через AccessTools, должны существовать в игровой сборке.
// Реальную подмену методов делает только игра (её Harmony собран под Unity Mono),
// но неверная цель — главная причина отказа патча — ловится здесь.
internal static class Program
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static int _failures;

    private static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (Exception ex)
        {
            // непойманное исключение в наборе роняло процесс отрицательным кодом, а гейт
            // проверял только «errorlevel 1» и считал упавший набор прошедшим
            Console.WriteLine("FAIL unhandled exception: " + ex);
            return 1;
        }
    }

    // Единственный реестр наборов: verify_all зовёт только --all, поэтому новый
    // набор нельзя «забыть» в командном файле (так с v188 молча выпадали тесты).
    // Флаги по одному остаются для локальной отладки подмножества.
    private static (string Flag, Func<int> Body)[] Suites(string[] args)
    {
        return new (string Flag, Func<int> Body)[]
        {
            ("--sync-audit", SyncAuditTests.Run),
            ("--positions", PositionStreamTests.Run),
            ("--latency", LatencyTests.Run),
            ("--effort", VehicleEffortTests.Run),
            ("--dependency", DependencyRegistryTests.Run),
            ("--depquery", DependencyRecoveryTests.Run),
            ("--reflection-targets", ReflectionTargetsTests.Run),
            ("--cargo", CargoReconciliationTests.Run),
            ("--nethealth", NetHealthTests.Run),
            ("--json", JsonCompactTests.Run),
            ("--protocol", ProtocolTests.Run),
            ("--guards", GuardTests.Run),
            ("--removal-throttle", RemovalThrottleTests.Run),
            ("--input-fuzz", InputFuzzTests.Run),
            ("--lan-warning", LanWarningTests.Run),
            ("--security-fixes", SecurityFixesTests.Run),
            ("--journal-repair", JournalRepairTests.Run),
            ("--misc-v205", MiscV205FixesTests.Run),
            ("--pump-handoff", PumpHandoffTests.Run),
            ("--rollback-taint", RollbackTaintTests.Run),
            ("--rollback-notes", RollbackNotesTests.Run),
            ("--save-path", SavePathTests.Run),
            ("--permissions", PermissionTests.Run),
            ("--deferred-quota", DeferredQuotaTests.Run),
            ("--deferred-gate", DeferredGateTests.Run),
            ("--operation-faults", OperationFaultTests.Run),
            ("--every-command", EveryCommandTests.Run),
            ("--simulator", SimulatorTests.Run),
            ("--inbound-budget", InboundBudgetTests.Run),
            ("--identity", IdentityWireTests.Run),
            ("--nonce-binding", NonceBindingTests.Run),
            ("--identity-privacy", IdentityPrivacyTests.Run),
            ("--hello-admission", HelloAdmissionTests.Run),
            ("--contracts", ContractTests.Run),
            ("--research-migration", ResearchMigrationTests.Run),
            ("--econ-replay", EconReplayTests.Run),
            ("--econ-ui-lifecycle", EconUiLifecycleTests.Run),
            ("--econ-region-lab", EconRegionLabTests.Run),
            ("--late-arrival", LateArrivalTests.Run),
            ("--econ-hypotheses", EconHypothesisTests.Run),
            ("--retest-delta", RetestDeltaTests.Run),
            ("--mods", ModTests.Run),
            ("--hygiene", HygieneTests.Run),
            ("--cursor", CursorCompressionTests.Run),
            ("--statics", () => StaticStateTests.Run(args.Contains("--update"))),
            ("--session-reset", SessionResetTests.Run),
            ("--track-guards", TrackGuardTests.Run),
            ("--replay-actor", ReplayActorTests.Run),
            ("--hostjournal", HostLocalJournalTests.Run),
            ("--outbox-security", OutboxSecurityTests.Run),
            ("--loan", LoanTests.Run),
#if !GAME_089
            // проверяют API обновлений 25.12 и 0.90.0.1, в игре 0.89 его нет
            ("--update-compat", UpdateCompatTests.Run),
            ("--update-compat-0901", UpdateCompat0901Tests.Run),
#endif
            ("--player-bugs", PlayerBugTests.Run),
            ("--player-polish", PlayerPolishTests.Run),
            ("--party-backups", PartyBackupTests.Run),
            ("--join", JoinFlowTests.Run),
            ("--blocks", WorldBlocksTests.Run),
            ("--metrics", MetricsTests.Run),
            ("--link-check", LinkCheckTests.Run),
        };
    }

    // Все наборы одним процессом: падение набора не останавливает остальные,
    // итог печатается таблицей. Экономия — на старте dotnet run на каждый набор;
    // сами проверки (десятки мс) и так быстры, ускорять их нечего.
    private static int RunAll((string Flag, Func<int> Body)[] suites)
    {
        var failed = new List<string>();
        var total = Stopwatch.StartNew();

        // Ядро (проверки целей патчей) — путь без аргументов; оно копит _failures,
        // поэтому идёт первым и счётчик потом сбрасывается.
        if (!RunOne("(core) patch targets", () => Run(Array.Empty<string>())))
            failed.Add("(core)");
        _failures = 0;

        foreach (var suite in suites)
        {
            if (!RunOne(suite.Flag, suite.Body))
                failed.Add(suite.Flag);
        }

        total.Stop();
        Console.WriteLine(failed.Count == 0
            ? "=== ALL SUITES PASSED (" + suites.Length + " наборов + ядро, " + total.Elapsed.TotalSeconds.ToString("0.0") + "s) ==="
            : "=== FAILED: " + string.Join(", ", failed) + " ===");
        return failed.Count == 0 ? 0 : 1;
    }

    private static bool RunOne(string name, Func<int> body)
    {
        var sw = Stopwatch.StartNew();
        int rc;
        try
        {
            rc = body();
        }
        catch (Exception ex)
        {
            sw.Stop();
            Console.WriteLine("=== suite " + name + ": EXCEPTION " + ex.Message + " (" + sw.Elapsed.TotalSeconds.ToString("0.00") + "s) ===");
            return false;
        }
        sw.Stop();
        Console.WriteLine("=== suite " + name + ": rc=" + rc + " (" + sw.Elapsed.TotalSeconds.ToString("0.00") + "s) ===");
        return rc == 0;
    }

    private static int Run(string[] args)
    {
        var suites = Suites(args);
        if (args.Contains("--all")) return RunAll(suites);
        foreach (var suite in suites)
        {
            if (args.Contains(suite.Flag)) return suite.Body();
        }
        Console.WriteLine("Game assembly: " + typeof(WorldManager).Assembly.FullName);

        CheckMethod(typeof(BuilderTool), "BuildGhost");
        CheckMethod(typeof(BuilderTool), "RemoveObstacles");
        CheckMethod(typeof(BuilderTool), "OnUpdate");
        CheckField(typeof(BuilderTool), "_obstacles");
        CheckProperty(typeof(BuilderTool), "Ghost");

        CheckMethod(typeof(WorldManager), "FlattenHeight");
        CheckMethod(typeof(VoxelTycoon.Tracks.Rails.RailSignal), "InvalidateState");
CheckMethod(typeof(VoxelTycoon.Researches.ResearchManager), "CompleteDay");
        CheckMethod(typeof(VoxelTycoon.Researches.ResearchManager), "GetProgress");
        CheckMethod(typeof(VoxelTycoon.Researches.ResearchManager), "GetRemainingDays");
        CheckMethod(typeof(VoxelTycoon.Researches.ResearchManager), "GetCompletedDays");
        CheckField(typeof(VoxelTycoon.Researches.ResearchManager), "_states");
        CheckMethod(typeof(VoxelTycoon.Game.UI.RegionDetailsWindowContent), "Unlock");
        CheckMethod(typeof(VoxelTycoon.Game.UI.RegionDetailsWindowContent), "InvalidateUnlockButton");
        CheckField(typeof(VoxelTycoon.Game.UI.RegionDetailsWindowContent), "_region");
        CheckField(typeof(VoxelTycoon.Researches.ResearchManager), "_labs");
        CheckMethod(typeof(VoxelTycoon.Researches.ResearchManager), "Complete");
        CheckMethod(typeof(VoxelTycoon.Electricity.Wire), "Apply");
        CheckMethod(typeof(CompanyManager), "get_CurrentCompany");
        CheckMethod(typeof(Store), "TryAcceptTransaction");
        CheckMethod(typeof(VirtualCargoStorage), "TryAcceptTransaction");
        CheckMethod(typeof(VehicleDepot), "SellVehicle");
        CheckMethod(typeof(VehicleMaintenanceManager), "TryDoMaintenance");
        CheckMethod(typeof(VoxelTycoon.Electricity.Pole), "ConnectTo");
        CheckMethod(typeof(TimeManager), "set_TimeScale");
        CheckMethod(typeof(TimeManager), "set_ForcedPause");
        CheckMethod(typeof(VoxelTycoon.Cities.City), "Grow");
        CheckMethod(typeof(VoxelTycoon.Cities.CityRoadSpawner), "SpawnRoad");
        CheckMethod(typeof(VoxelTycoon.Tracks.Roads.Car), "InvalidateAllowedVelocity");
        CheckMethod(typeof(VoxelTycoon.Game.UI.CityWindow), "Prepare");
        CheckMethod(typeof(VoxelTycoon.Game.UI.LabWindow), "Prepare");
        CheckMethod(typeof(VoxelTycoon.Game.UI.WarehouseWindow), "Prepare");
        CheckMethod(typeof(VoxelTycoon.Game.UI.DeviceWindow), "Prepare");
        CheckMethod(typeof(VoxelTycoon.Game.UI.CompanyWindow), "StartUpgradeSequence");
        CheckMethod(typeof(VoxelTycoon.Tracks.VehicleReplacementManager), "SetMoneyThreshold");
        CheckMethod(typeof(VoxelTycoon.Tracks.VehicleReplacementManager), "Create");
        CheckMethod(typeof(VoxelTycoon.Buildings.Headquarters), "Upgrade");
        CheckMethod(typeof(VoxelTycoon.Buildings.Headquarters), "CanUpgrade");
        CheckMethod(typeof(VoxelTycoon.Buildings.Headquarters), "SetLevel");
        CheckMethod(typeof(VoxelTycoon.Buildings.Headquarters), "GetCompanyValue");
        CheckProperty(typeof(VoxelTycoon.Game.UI.CityWindow), "City");
        CheckProperty(typeof(VoxelTycoon.Game.UI.LabWindow), "Lab");
        CheckProperty(typeof(VoxelTycoon.Game.UI.WarehouseWindow), "Warehouse");
        CheckProperty(typeof(VoxelTycoon.Game.UI.DeviceWindow), "Device");
        CheckMethod(typeof(BuilderTool), "CanBuild");

        // Этап 1: WorldStateSync + фонды/связи
        CheckMethod(typeof(VoxelTycoon.Game.UI.CityWindowOverviewTabGrowthCard), "Fund");
        CheckField(typeof(VoxelTycoon.Game.UI.CityWindowOverviewTabCard), "<City>k__BackingField");
        CheckMethod(typeof(VoxelTycoon.Game.UI.MineWindowOverviewTab), "Update");
        CheckMethod(typeof(VoxelTycoon.Game.UI.MineWindowOverviewTab), "OnSelect");
        CheckField(typeof(VoxelTycoon.Game.UI.MineWindowOverviewTab), "_mine");
        CheckProperty(typeof(VoxelTycoon.Buildings.Mine), "Deposit");
        CheckMethod(typeof(VoxelTycoon.Buildings.Mine), "FindDeposit");
        CheckMethod(typeof(VoxelTycoon.Buildings.Mine), "Initialize");
        CheckField(typeof(VoxelTycoon.Buildings.Mine), "_initialized");
        CheckMethod(typeof(VoxelTycoon.Game.UI.StoreWindowOverviewTabFooter), "DoAction");
        CheckField(typeof(VoxelTycoon.Game.UI.StoreWindowOverviewTabFooter), "_demand");
        CheckMethod(typeof(StorageNetworkManager), "SetIsEnabled");
        CheckMethod(typeof(StorageNetworkManager), "GetIsEnabled");
        CheckField(typeof(StorageNetworkManager), "_isEnabled");
        CheckField(typeof(StorageNetworkManager), "_idToNode");
        CheckMethod(typeof(DepositManager), "FindById");
        CheckProperty(typeof(Deposit), "Count");
        CheckProperty(typeof(Company), "Value");
        CheckField(typeof(Company), "<Value>k__BackingField");
        CheckProperty(typeof(VoxelTycoon.Cities.City), "LastFundTime");
        CheckField(typeof(VoxelTycoon.Cities.City), "<LastFundTime>k__BackingField");
        CheckProperty(typeof(VoxelTycoon.Cities.CityDemand), "AcceptsFunding");
        CheckProperty(typeof(VoxelTycoon.Cities.CityDemand), "FundPrice");
        CheckMethod(typeof(VoxelTycoon.Cities.CityDemand), "Fund");
        CheckField(typeof(VoxelTycoon.Cities.CityDemand), "_closingWarningValue");
        CheckMethod(typeof(VoxelTycoon.Cities.City), "Fund");
        CheckProperty(typeof(VoxelTycoon.Cities.City), "AcceptsFunding");
        CheckProperty(typeof(VoxelTycoon.Cities.City), "FundPrice");
        CheckProperty(typeof(VoxelTycoon.Tracks.VehicleUnit), "Wear");
        CheckProperty(typeof(VoxelTycoon.Tracks.VehicleUnit), "WearTime");
        CheckProperty(typeof(VoxelTycoon.Tracks.VehicleUnit), "ServiceCounter");
        CheckField(typeof(VoxelTycoon.Tracks.VehicleUnit), "<Wear>k__BackingField");
        CheckField(typeof(VoxelTycoon.Tracks.VehicleUnit), "<WearTime>k__BackingField");
        CheckProperty(typeof(VoxelTycoon.Tracks.Vehicle), "Units");

        CheckMethod(typeof(TrackBuilderTool<Road, RoadBridge, RoadTunnel, Direction4>), "BuildGhosts");
        CheckMethod(typeof(TrackBuilderTool<Road, RoadBridge, RoadTunnel, Direction4>), "OnUpdate");
        CheckMethod(typeof(TrackBuilderTool<Rail, RailBridge, RailTunnel, Direction8>), "OnUpdate");
        CheckMethod(typeof(TrackBuilderTool<Conveyor, ConveyorBridge, ConveyorTunnel, Direction4>), "OnUpdate");
        CheckMethod(typeof(TrackBuilderTool<Pipe, PipeBridge, PipeTunnel, Direction4>), "OnUpdate");
        CheckMethod(typeof(TrackBuilderTool<Rail, RailBridge, RailTunnel, Direction8>), "BuildGhosts");
        CheckMethod(typeof(TrackBuilderTool<Conveyor, ConveyorBridge, ConveyorTunnel, Direction4>), "BuildGhosts");
        CheckMethod(typeof(TrackBuilderTool<Pipe, PipeBridge, PipeTunnel, Direction4>), "BuildGhosts");
        CheckProperty(typeof(TrackBuilderTool<Road, RoadBridge, RoadTunnel, Direction4>), "TracksToBuild");
        CheckProperty(typeof(TrackBuilderTool<Road, RoadBridge, RoadTunnel, Direction4>), "TracksToRemove");
        CheckProperty(typeof(TrackBuilderTool<Rail, RailBridge, RailTunnel, Direction8>), "TracksToBuild");
        CheckProperty(typeof(TrackBuilderTool<Rail, RailBridge, RailTunnel, Direction8>), "TracksToRemove");
        CheckProperty(typeof(TrackBuilderTool<Conveyor, ConveyorBridge, ConveyorTunnel, Direction4>), "TracksToBuild");
        CheckProperty(typeof(TrackBuilderTool<Conveyor, ConveyorBridge, ConveyorTunnel, Direction4>), "TracksToRemove");
        CheckProperty(typeof(TrackBuilderTool<Pipe, PipeBridge, PipeTunnel, Direction4>), "TracksToBuild");
        CheckProperty(typeof(TrackBuilderTool<Pipe, PipeBridge, PipeTunnel, Direction4>), "TracksToRemove");

        CheckMethod(typeof(VoxelTycoon.Buildings.Building), "Remove");
        CheckMethod(typeof(VoxelTycoon.Tracks.Vehicle), "ExplodeUnits");
        CheckMethod(typeof(VoxelTycoon.Game.UI.VehicleWindow), "InitializeFrame");
        CheckMethod(typeof(VoxelTycoon.Game.UI.DepotWindowContent), "Initialize");
        CheckMethod(typeof(VoxelTycoon.Game.UI.FleetWindowContent.FleetWindowPage), "ResetRows");
        CheckMethod(typeof(VoxelTycoon.Game.UI.StationWindow), "InitializeFrame");
        CheckMethod(typeof(VoxelTycoon.Game.UI.VehicleRoutePickerItem), "Initialize");
        CheckMethod(typeof(VoxelTycoon.Game.UI.VehicleRouteFilterPickerItem), "Initialize");
        CheckProperty(typeof(VoxelTycoon.UI.Windows.RichWindow), "TitleElement");
        CheckField(typeof(VoxelTycoon.Game.UI.VehicleWindow), "_headerView");
        CheckProperty(typeof(VoxelTycoon.Buildings.Building), "City");
        CheckProperty(typeof(VoxelTycoon.Buildings.Building), "Position");
        CheckProperty(typeof(VoxelTycoon.Buildings.Building), "Rotation");
        CheckProperty(typeof(VoxelTycoon.Buildings.Building), "AssetId");
        CheckMethod(typeof(VoxelTycoon.Buildings.Building), "Build");
        CheckMethod(typeof(VoxelTycoon.Buildings.Building), "Place");

        CheckMethod(typeof(VoxelTycoon.Buildings.BuildingManager), "GetAll", true);
        CheckEvent(typeof(VoxelTycoon.Buildings.BuildingManager), "BuildingRemoved");

        CheckProperty(typeof(VehicleStation), "Platforms");
        CheckProperty(typeof(VehicleDepot), "SpawnConnection");
        CheckProperty(typeof(VehicleDepot), "DespawnConnection");
        CheckProperty(typeof(ConveyorOperator), "SpawnConnections");
        CheckMethod(typeof(Track), "GetConnection");

        // BuildingExtraSync.CaptureFromTool: full recipe track enumeration for
        // stations/depots, bypassing the TrackIndex/Spawn-DespawnConnectionIndex
        // filtering that Platforms/SpawnConnection apply.
        CheckMethod(typeof(VehicleStationBuilderTool), "GetRecipes");
        CheckMethod(typeof(VehicleStationBuilderTool), "GetTrack");
        CheckMethod(typeof(VehicleDepotBuilderTool), "GetRecipes");
        CheckMethod(typeof(VehicleDepotBuilderTool), "GetTrack");

        CheckMethod(typeof(RoadManager), "Take");
        CheckMethod(typeof(RailManager), "Take");
        CheckMethod(typeof(ConveyorManager), "Take");
        CheckMethod(typeof(PipeManager), "Take");
        CheckProperty(typeof(Rail), "ElectrificationMode");

        CheckProperty(typeof(VoxelTycoon.Company), "Money");
        CheckMethod(typeof(VoxelTycoon.Company), "AddMoney");
        CheckMethod(typeof(VoxelTycoon.CompanyManager), "Get");

        // TaskStateSync: рефлексия по закрытым членам задач/расписания/счётчиков.
        CheckProperty(typeof(VehicleSchedule), "CurrentTask");
        CheckProperty(typeof(VehicleSchedule), "OverrideTask");
        CheckProperty(typeof(VehicleSchedule), "TraverseOrderInversed");
        CheckProperty(typeof(VehicleStationTask), "CurrentSubTask");
        CheckProperty(typeof(TransferTask), "State");
        CheckField(typeof(RefitTask), "_action");
        CheckField(typeof(WaitTask), "_action");
        CheckField(typeof(VoxelTycoon.Tracks.Tasks.VehicleTaskDelayedAction), "_endTime");
        CheckField(typeof(UnitsTask), "_warning");
        CheckMethod(typeof(VehicleSchedule), "CopyTaskIndexFrom", true);
        CheckMethod(typeof(VehicleSchedule), "GetExpectedTask");
        CheckProperty(typeof(Vehicle), "CurrentTask");
        CheckMethod(typeof(Vehicle), "IsDestinationReached");
        CheckMethod(typeof(VehicleStation), "GetOperationFineMultiplier", true);
        CheckProperty(typeof(Vehicle), "ItemsTransferredCounter");
        CheckProperty(typeof(Vehicle), "MoneyEarnedCounter");
        CheckProperty(typeof(VehicleStation), "ItemsProcessedCounter");
        CheckProperty(typeof(VehicleStation), "MoneyEarnedCounter");
        CheckProperty(typeof(VehicleStation), "VehiclesServicedCounter");
        CheckField(typeof(TimeSpanCounter<int>), "_currentDay");
        CheckField(typeof(TimeSpanCounter<int>), "_currentIndex");
        CheckField(typeof(TimeSpanCounter<int>), "<Lifetime>k__BackingField");
        CheckMethod(typeof(TimeSpanCounter<int>), "Set", true);
        CheckMethod(typeof(TimeSpanCounter<double>), "Set", true);
        CheckProperty(typeof(TimeSpanCounter<int>), "Days");
        CheckMethod(typeof(DriveToDepotOverrideTask), "Initialize", true);
        CheckMethod(typeof(VoxelTycoon.Tracks.VehicleMaintenanceManager), "TryDoMaintenance");
        CheckMethod(typeof(VoxelTycoon.StorageNetworkManager), "RegisterNode");
        CheckMethod(typeof(VoxelTycoon.StorageNetworkManager), "RegisterStorage");
        CheckMethod(typeof(VoxelTycoon.Tracks.Conveyors.ConveyorConnector), "GetConnectedNodes");
        CheckMethod(typeof(VoxelTycoon.Game.UI.MineWindow), "Prepare");

        CheckOperationStreamsSemantics();
        CheckObjectVersionsSemantics();
        CheckMutationJournalSemantics();
        CheckWorldStateReflectionSemantics();
        CheckStaleGuardAndReplayCollapseSemantics();
        CheckMessageClassification();
        // v176: сверка критичных reflection-целей против УСТАНОВЛЕННОЙ DLL игры —
        // имена типов/членов проверяются здесь, до живого запуска
        Check("REFLECTION-SMOKE: все критичные цели игры найдены", VoxelTycoonMP.ReflectionSmoke.Run() == 0);
        CheckCounterCrossGenericSemantics();

        // Незарегистрированный патч = мёртвая логика (так было с детекторами правок
        // подзадач и событиями переходов): каждый [HarmonyPatch]-класс обязан быть
        // в ModEntry.PatchClasses.
        Type[] registered = VoxelTycoonMP.ModEntry.PatchClasses;
        foreach (Type patchClass in typeof(VoxelTycoonMP.ModEntry).Assembly.GetTypes())
        {
            // Патчи меню (AddMenuItems и Continue) применяются в MainMenuEntry (меню-сессия),
            // а не в ModEntry (игровая сессия) — легитимное исключение.
            if (!patchClass.GetCustomAttributes<HarmonyPatch>(false).Any()
                || Array.Exists(registered, t => t == patchClass)
                || patchClass.Name == "MainMenuFrame_AddMenuItems_Patch"
                || patchClass.Name == "MainMenuFrame_Continue_Patch")
            {
                continue;
            }
            Fail($"патч НЕ зарегистрирован в ModEntry.PatchClasses: {patchClass.Name}");
        }
        // Обратная проверка: каждый зарегистрированный класс ОБЯЗАН нести хотя бы один
        // [HarmonyPatch] — иначе CreateClassProcessor применит НИЧЕГО и молча logged OK
        // (живой баг: атрибут BuilderTool.OnUpdate «уехал» на соседний класс при вставке,
        // FinishPendingBuildMessage отключился, постройки хоста не отправлялись).
        foreach (Type patchClass in registered)
        {
            if (!patchClass.GetCustomAttributes<HarmonyPatch>(false).Any())
            {
                Fail($"зарегистрированный патч НЕ ИМЕЕТ [HarmonyPatch]-атрибута: {patchClass.Name}");
            }
        }

        CheckAmbiguousPatchTargets();
        CheckInjectedPatchFields();

        RunExtensionSpike();
        RunPeerRegistryTests();
        RunSharedStateTests();

        // C1: сбой части операции обязан помечать её «применена частично», а не
        // молча проглатываться — иначе операция числится APPLIED при недоначисленном мире
        VoxelTycoonMP.MpOpContext.EndOp();
        VoxelTycoonMP.MpOpContext.Fail("apply_error", "PatchTest.FailProbe", new InvalidOperationException("probe"));
        Check("MPOP: Fail помечает операцию частичной с reasonId",
            VoxelTycoonMP.MpOpContext.PartialApply
            && VoxelTycoonMP.MpOpContext.PartialReason != null
            && VoxelTycoonMP.MpOpContext.PartialReason.StartsWith("apply_error:", StringComparison.Ordinal));
        VoxelTycoonMP.MpOpContext.EndOp();

        Console.WriteLine(_failures == 0 ? "ALL PATCH TARGET CHECKS PASSED" : _failures + " FAILURES");
        return _failures == 0 ? 0 : 1;
    }

    // Дважды один и тот же баг уже стоил рабочего дня: [HarmonyPatch(typeof(X), "Method")]
    // без списка типов аргументов, а Method у X перегружен -> Harmony бросает
    // AmbiguousMatchException, TryApplyPatch её ловит и пишет одну строку в лог, патч НЕ
    // применяется, и мод молча теряет кусок логики (так было с CreateLocation и с
    // StorageNetworkManager.Move). Здесь это ловится автоматически: проходим по всем
    // [HarmonyPatch] в собранной DLL мода и требуем, чтобы у цели без явных типов
    // аргументов была ровно одна перегрузка.
    // ── Поведенческий тест журнала операций (фаза 1/ревью-фиксы 3): чистый C#,
    // без Unity — проверяет СМЫСЛ гарантий, а не только существование целей.
    // Этап 4: версии объектов/зон — плановый набор, инкремент, подмножество.
    // Этап 5: журнал мутаций — открыт/закрыт, полнота, деньги-инверсия.
    // Аудит B1/A1: StaleGuard (per-тип окно устаревания + сброс по миру)
    // и схлопывание реплея (числовой парсинг "Type":N — COLLAPSIBLE типы).
    // v176: единая таблица классификации — enforcement. Новый MsgType без записи
    // или с неверным флагом обязан ронять ЭТОТ чек на ближайшей сборке, а не
    // молча теряться в ручных реестрах (как CameraPosition с v171 по v175).
    private static void CheckMessageClassification()
    {
        // 1) полнота: каждый член енума имеет ЯВНУЮ запись (хоть None)
        bool complete = true;
        string firstMissing = null;
        foreach (VoxelTycoonMP.Net.MsgType v in Enum.GetValues(typeof(VoxelTycoonMP.Net.MsgType)))
        {
            if (!VoxelTycoonMP.Net.MessageClassification.Entries.ContainsKey(v))
            {
                complete = false;
                firstMissing = v.ToString();
                break;
            }
        }
        Check("MSGCLASS: таблица покрывает ВСЕ MsgType" + (complete ? "" : " (нет: " + firstMissing + ")"), complete);

        // 2) командность + права (спот-чеки контрактов)
        Check("MSGCLASS: BuildIntent — команда, право Buildings",
            VoxelTycoonMP.Net.MessageClassification.IsCommand(VoxelTycoonMP.Net.MsgType.BuildIntent)
            && VoxelTycoonMP.Net.MessageClassification.PermissionOf(VoxelTycoonMP.Net.MsgType.BuildIntent) == VoxelTycoonMP.Net.MsgRequiredPermission.Buildings);
        // право «Финансы» (было: без права — гость без прав тратил деньги кооп-компании)
        Check("MSGCLASS: денежные интенты — команды с правом Finance (Loan/CityFund/Hq)",
            VoxelTycoonMP.Net.MessageClassification.IsCommand(VoxelTycoonMP.Net.MsgType.LoanIntent)
            && VoxelTycoonMP.Net.MessageClassification.IsCommand(VoxelTycoonMP.Net.MsgType.CityFundIntent)
            && VoxelTycoonMP.Net.MessageClassification.IsCommand(VoxelTycoonMP.Net.MsgType.HqUpgradeIntent)
            && VoxelTycoonMP.Net.MessageClassification.PermissionOf(VoxelTycoonMP.Net.MsgType.LoanIntent) == VoxelTycoonMP.Net.MsgRequiredPermission.Finance
            && VoxelTycoonMP.Net.MessageClassification.PermissionOf(VoxelTycoonMP.Net.MsgType.CityFundIntent) == VoxelTycoonMP.Net.MsgRequiredPermission.Finance
            && VoxelTycoonMP.Net.MessageClassification.PermissionOf(VoxelTycoonMP.Net.MsgType.HqUpgradeIntent) == VoxelTycoonMP.Net.MsgRequiredPermission.Finance);
        Check("MSGCLASS: IsCommandType делегирует таблице",
            VoxelTycoonMP.Net.NetSession.IsCommandType(VoxelTycoonMP.Net.MsgType.BuildIntent)
            && !VoxelTycoonMP.Net.NetSession.IsCommandType(VoxelTycoonMP.Net.MsgType.Chat)
            && !VoxelTycoonMP.Net.NetSession.IsCommandType(VoxelTycoonMP.Net.MsgType.StatsSync));

        // 2б) направление (этап 3): диспетчер отбрасывает сообщение, пришедшее не с той
        //     стороны, ДО обработчика — поэтому ошибка в таблице = сломанная функция или дыра.
        //     Проверяются правила согласованности и типы, подделка которых опасна.
        string badCommand = null, badPermission = null, badLane = null;
        foreach (var pair in VoxelTycoonMP.Net.MessageClassification.Entries)
        {
            bool isCommand = (pair.Value.Flags & VoxelTycoonMP.Net.MsgClassFlags.Command) != 0;
            if (isCommand && pair.Value.Direction == VoxelTycoonMP.Net.MsgDirection.ToClient)
            {
                badCommand = badCommand ?? pair.Key.ToString();
            }
            if (pair.Value.Permission != VoxelTycoonMP.Net.MsgRequiredPermission.None && !isCommand)
            {
                badPermission = badPermission ?? pair.Key.ToString();
            }
            if ((pair.Value.Flags & VoxelTycoonMP.Net.MsgClassFlags.WorldOrdered) != 0 && pair.Value.Direction == VoxelTycoonMP.Net.MsgDirection.ToHost)
            {
                badLane = badLane ?? pair.Key.ToString();
            }
        }
        Check("MSGDIR: команда никогда не ToClient (её обязан принять хост)" + (badCommand == null ? "" : " — " + badCommand), badCommand == null);
        Check("MSGDIR: право задано только у команд (гейт прав живёт в конвейере команд)" + (badPermission == null ? "" : " — " + badPermission), badPermission == null);
        Check("MSGDIR: полоса World (хост→клиент) не назначена типам ToHost" + (badLane == null ? "" : " — " + badLane), badLane == null);
        VoxelTycoonMP.Net.MsgType[] hostAuthoritative =
        {
            VoxelTycoonMP.Net.MsgType.MoneySync, VoxelTycoonMP.Net.MsgType.PermissionSync, VoxelTycoonMP.Net.MsgType.PartyRules,
            VoxelTycoonMP.Net.MsgType.VersionMismatch, VoxelTycoonMP.Net.MsgType.AdmissionDenied, VoxelTycoonMP.Net.MsgType.Tainted,
            VoxelTycoonMP.Net.MsgType.SessionClosing, VoxelTycoonMP.Net.MsgType.CompanyAssignment, VoxelTycoonMP.Net.MsgType.TimeSync,
            VoxelTycoonMP.Net.MsgType.OperationResult, VoxelTycoonMP.Net.MsgType.BuildConfirmed, VoxelTycoonMP.Net.MsgType.PlayersSync,
            VoxelTycoonMP.Net.MsgType.CompanyResearchSync, VoxelTycoonMP.Net.MsgType.ResearchDone
        };
        string clientCanForge = null;
        foreach (var authoritative in hostAuthoritative)
        {
            if (VoxelTycoonMP.Net.MessageClassification.AcceptedBy(authoritative, receiverIsHost: true))
            {
                clientCanForge = clientCanForge ?? authoritative.ToString();
            }
        }
        Check("MSGDIR: авторитарные сообщения хоста хост от клиента НЕ принимает" + (clientCanForge == null ? "" : " — " + clientCanForge), clientCanForge == null);
        Check("MSGDIR: интент принимает только хост, подтверждение-команду — обе стороны",
            VoxelTycoonMP.Net.MessageClassification.AcceptedBy(VoxelTycoonMP.Net.MsgType.BuildIntent, receiverIsHost: true)
            && !VoxelTycoonMP.Net.MessageClassification.AcceptedBy(VoxelTycoonMP.Net.MsgType.BuildIntent, receiverIsHost: false)
            && VoxelTycoonMP.Net.MessageClassification.AcceptedBy(VoxelTycoonMP.Net.MsgType.TrackBuildConfirmed, receiverIsHost: true)
            && VoxelTycoonMP.Net.MessageClassification.AcceptedBy(VoxelTycoonMP.Net.MsgType.TrackBuildConfirmed, receiverIsHost: false));
        Check("MSGDIR: отмена плана сноса не гейтится правом (должна проходить после его отзыва)",
            VoxelTycoonMP.Net.MessageClassification.PermissionOf(VoxelTycoonMP.Net.MsgType.RemovalCancel) == VoxelTycoonMP.Net.MsgRequiredPermission.None
            && VoxelTycoonMP.Net.MessageClassification.PermissionOf(VoxelTycoonMP.Net.MsgType.RemovalConfirm) == VoxelTycoonMP.Net.MsgRequiredPermission.Demolish);
        // переоснащение вагона применяет только хост (клиент получает результат снимком
        // ProductionSync) — подделка от хоста клиентом должна отбрасываться диспетчером
        Check("MSGDIR: переоснащение вагона — команда ToHost с правом Vehicles",
            VoxelTycoonMP.Net.MessageClassification.DirectionOf(VoxelTycoonMP.Net.MsgType.VehicleUnitStorageIntent) == VoxelTycoonMP.Net.MsgDirection.ToHost
            && VoxelTycoonMP.Net.MessageClassification.IsCommand(VoxelTycoonMP.Net.MsgType.VehicleUnitStorageIntent)
            && VoxelTycoonMP.Net.MessageClassification.PermissionOf(VoxelTycoonMP.Net.MsgType.VehicleUnitStorageIntent) == VoxelTycoonMP.Net.MsgRequiredPermission.Vehicles
            && !VoxelTycoonMP.Net.MessageClassification.AcceptedBy(VoxelTycoonMP.Net.MsgType.VehicleUnitStorageIntent, receiverIsHost: false));

        // 3) коллапс replay: камера теперь сворачивается per-actor (v176), пинг — глобально,
        //    команды не коллапсируются никогда
        Check("MSGCLASS: CameraPosition коллапс per-actor (v176)",
            VoxelTycoonMP.Net.MessageClassification.IsCollapsible((int)VoxelTycoonMP.Net.MsgType.CameraPosition, out bool camPerActor) && camPerActor);
        Check("MSGCLASS: Ping коллапс без per-actor",
            VoxelTycoonMP.Net.MessageClassification.IsCollapsible((int)VoxelTycoonMP.Net.MsgType.Ping, out bool pingPerActor) && !pingPerActor);
        Check("MSGCLASS: команды не коллапсируются",
            !VoxelTycoonMP.Net.MessageClassification.IsCollapsible((int)VoxelTycoonMP.Net.MsgType.BuildIntent, out _));

        // 4) bypass/pump/legacy/bulk — контрактные спот-чеки
        Check("MSGCLASS: TransferAbort и SaveOffer — bypass replay",
            VoxelTycoonMP.Net.MessageClassification.BypassesReplay(VoxelTycoonMP.Net.MsgType.TransferAbort)
            && VoxelTycoonMP.Net.MessageClassification.BypassesReplay(VoxelTycoonMP.Net.MsgType.SaveOffer));
        Check("MSGCLASS: Chat/Ping — не bypass",
            !VoxelTycoonMP.Net.MessageClassification.BypassesReplay(VoxelTycoonMP.Net.MsgType.Chat)
            && !VoxelTycoonMP.Net.MessageClassification.BypassesReplay(VoxelTycoonMP.Net.MsgType.Ping));
        Check("MSGCLASS: SaveChunk/Hello/TransferStart — pump-flow",
            VoxelTycoonMP.Net.MessageClassification.IsPumpFlow(VoxelTycoonMP.Net.MsgType.SaveChunk)
            && VoxelTycoonMP.Net.MessageClassification.IsPumpFlow(VoxelTycoonMP.Net.MsgType.Hello)
            && VoxelTycoonMP.Net.MessageClassification.IsPumpFlow(VoxelTycoonMP.Net.MsgType.TransferStart));
        Check("MSGCLASS: VehiclePositionsV2/CityDemandSync/HostSaveRequest — legacy",
            VoxelTycoonMP.Net.MessageClassification.IsLegacy(VoxelTycoonMP.Net.MsgType.VehiclePositionsV2)
            && VoxelTycoonMP.Net.MessageClassification.IsLegacy(VoxelTycoonMP.Net.MsgType.CityDemandSync)
            && VoxelTycoonMP.Net.MessageClassification.IsLegacy(VoxelTycoonMP.Net.MsgType.HostSaveRequest));
        Check("MSGCLASS: StatsSync/WorldStateSync — bulk; Chat — не bulk",
            VoxelTycoonMP.Net.MessageClassification.IsBulk(VoxelTycoonMP.Net.MsgType.StatsSync)
            && VoxelTycoonMP.Net.MessageClassification.IsBulk(VoxelTycoonMP.Net.MsgType.WorldStateSync)
            && !VoxelTycoonMP.Net.MessageClassification.IsBulk(VoxelTycoonMP.Net.MsgType.Chat));

        // 5) коллапс камеры в реальном механизме: два игрока — по одному хвосту
        VoxelTycoonMP.Net.HostPeerRegistry.Clear();
        VoxelTycoonMP.Net.HostPeerRegistry.Open(45, "CamProbe", "n-cam");
        int camType = (int)VoxelTycoonMP.Net.MsgType.CameraPosition;
        VoxelTycoonMP.Net.HostPeerRegistry.EnqueueReplay(45, "{\"Type\":" + camType + ",\"ActorPlayerId\":7,\"X\":1}");
        VoxelTycoonMP.Net.HostPeerRegistry.EnqueueReplay(45, "{\"Type\":" + camType + ",\"ActorPlayerId\":7,\"X\":2}");
        VoxelTycoonMP.Net.HostPeerRegistry.EnqueueReplay(45, "{\"Type\":" + camType + ",\"ActorPlayerId\":8,\"X\":3}");
        var camDelivered = new System.Collections.Generic.List<string>();
        int camN = VoxelTycoonMP.Net.HostPeerRegistry.FlushReplay(45, (json, key) => camDelivered.Add(json));
        Check("MSGCLASS-REPLAY: камера — последняя на игрока (2 из 3), не 1 и не 3",
            camN == 2 && camDelivered.Count == 2
            && camDelivered.Any(j => j.Contains("\"X\":2")) && camDelivered.Any(j => j.Contains("\"X\":3"))
            && camDelivered.All(j => !j.Contains("\"X\":1")));
        VoxelTycoonMP.Net.HostPeerRegistry.Clear();

        // ── v182: полосы ──
        Check("LANE: подтверждения мира -> World",
            VoxelTycoonMP.Net.MessageClassification.LaneOf(VoxelTycoonMP.Net.MsgType.BuildConfirmed) == VoxelTycoonMP.Net.MsgLane.World
            && VoxelTycoonMP.Net.MessageClassification.LaneOf(VoxelTycoonMP.Net.MsgType.TrackBuildConfirmed) == VoxelTycoonMP.Net.MsgLane.World
            && VoxelTycoonMP.Net.MessageClassification.LaneOf(VoxelTycoonMP.Net.MsgType.DemolishConfirmed) == VoxelTycoonMP.Net.MsgLane.World
            && VoxelTycoonMP.Net.MessageClassification.LaneOf(VoxelTycoonMP.Net.MsgType.VehicleLifecycle) == VoxelTycoonMP.Net.MsgLane.World
            && VoxelTycoonMP.Net.MessageClassification.LaneOf(VoxelTycoonMP.Net.MsgType.RouteSyncMsg) == VoxelTycoonMP.Net.MsgLane.World
            && VoxelTycoonMP.Net.MessageClassification.LaneOf(VoxelTycoonMP.Net.MsgType.ConveyorReset) == VoxelTycoonMP.Net.MsgLane.World);
        Check("LANE: StatsSync/CitySync/WorldStateSync/MoneySync/Fleet -> Snapshot",
            VoxelTycoonMP.Net.MessageClassification.LaneOf(VoxelTycoonMP.Net.MsgType.StatsSync) == VoxelTycoonMP.Net.MsgLane.Snapshot
            && VoxelTycoonMP.Net.MessageClassification.LaneOf(VoxelTycoonMP.Net.MsgType.CitySync) == VoxelTycoonMP.Net.MsgLane.Snapshot
            && VoxelTycoonMP.Net.MessageClassification.LaneOf(VoxelTycoonMP.Net.MsgType.WorldStateSync) == VoxelTycoonMP.Net.MsgLane.Snapshot
            && VoxelTycoonMP.Net.MessageClassification.LaneOf(VoxelTycoonMP.Net.MsgType.MoneySync) == VoxelTycoonMP.Net.MsgLane.Snapshot
            && VoxelTycoonMP.Net.MessageClassification.LaneOf(VoxelTycoonMP.Net.MsgType.BuildingFleet) == VoxelTycoonMP.Net.MsgLane.Snapshot);
        Check("LANE: Cursor/Camera/Ghost/Chat -> Ephemeral",
            VoxelTycoonMP.Net.MessageClassification.LaneOf(VoxelTycoonMP.Net.MsgType.CursorPosition) == VoxelTycoonMP.Net.MsgLane.Ephemeral
            && VoxelTycoonMP.Net.MessageClassification.LaneOf(VoxelTycoonMP.Net.MsgType.CameraPosition) == VoxelTycoonMP.Net.MsgLane.Ephemeral
            && VoxelTycoonMP.Net.MessageClassification.LaneOf(VoxelTycoonMP.Net.MsgType.BuildGhostSync) == VoxelTycoonMP.Net.MsgLane.Ephemeral
            && VoxelTycoonMP.Net.MessageClassification.LaneOf(VoxelTycoonMP.Net.MsgType.Chat) == VoxelTycoonMP.Net.MsgLane.Ephemeral);
        Check("LANE: Hello/SaveChunk/TransferStart/Ping -> Control",
            VoxelTycoonMP.Net.MessageClassification.LaneOf(VoxelTycoonMP.Net.MsgType.Hello) == VoxelTycoonMP.Net.MsgLane.Control
            && VoxelTycoonMP.Net.MessageClassification.LaneOf(VoxelTycoonMP.Net.MsgType.SaveChunk) == VoxelTycoonMP.Net.MsgLane.Control
            && VoxelTycoonMP.Net.MessageClassification.LaneOf(VoxelTycoonMP.Net.MsgType.TransferStart) == VoxelTycoonMP.Net.MsgLane.Control
            && VoxelTycoonMP.Net.MessageClassification.LaneOf(VoxelTycoonMP.Net.MsgType.Ping) == VoxelTycoonMP.Net.MsgLane.Control);
    }

    private static void CheckStaleGuardAndReplayCollapseSemantics()
    {        try
        {
            // ── StaleGuard ──
            VoxelTycoonMP.StaleGuard.Reset();
            long s0 = VoxelTycoonMP.StaleGuard.NextOutgoing();
            long s1 = VoxelTycoonMP.StaleGuard.NextOutgoing();
            long s2 = VoxelTycoonMP.StaleGuard.NextOutgoing();
            Check("STALE: исходящий счётчик монотонный", s1 == s0 + 1 && s2 == s1 + 1 && s0 > 0);
            Check("STALE: seq=0 никогда не устаревает", !VoxelTycoonMP.StaleGuard.IsStale(VoxelTycoonMP.Net.MsgType.CitySync, "w1", 0));
            Check("STALE: до Accept новый seq не устаревает", !VoxelTycoonMP.StaleGuard.IsStale(VoxelTycoonMP.Net.MsgType.CitySync, "w1", s1));
            VoxelTycoonMP.StaleGuard.Accept(VoxelTycoonMP.Net.MsgType.CitySync, "w1", s1);
            Check("STALE: равный seq после Accept отклоняется", VoxelTycoonMP.StaleGuard.IsStale(VoxelTycoonMP.Net.MsgType.CitySync, "w1", s1));
            Check("STALE: меньший seq отклоняется", VoxelTycoonMP.StaleGuard.IsStale(VoxelTycoonMP.Net.MsgType.CitySync, "w1", s0));
            Check("STALE: больший seq проходит", !VoxelTycoonMP.StaleGuard.IsStale(VoxelTycoonMP.Net.MsgType.CitySync, "w1", s2));
            Check("STALE: другой тип независим", !VoxelTycoonMP.StaleGuard.IsStale(VoxelTycoonMP.Net.MsgType.WorldStateSync, "w1", s1));
            Check("STALE: новый мир стартует с чистого листа", !VoxelTycoonMP.StaleGuard.IsStale(VoxelTycoonMP.Net.MsgType.CitySync, "w2", 1));
            // v175 (верификация S6): ПРИНЯТИЕ нового мира больше не сбрасывает историю
            // прошлого — поздний пакет СТАРОГО мира обязан остаться stale
            VoxelTycoonMP.StaleGuard.Accept(VoxelTycoonMP.Net.MsgType.CitySync, "w2", 100);
            Check("STALE: старый мир stale после принятия нового (v175)", VoxelTycoonMP.StaleGuard.IsStale(VoxelTycoonMP.Net.MsgType.CitySync, "w1", s1));
            Check("STALE: старый мир stale и с малым seq (v175)", VoxelTycoonMP.StaleGuard.IsStale(VoxelTycoonMP.Net.MsgType.CitySync, "w1", 1));
            Check("STALE: новый мир продолжает принимать свежие", !VoxelTycoonMP.StaleGuard.IsStale(VoxelTycoonMP.Net.MsgType.CitySync, "w2", 101));
            VoxelTycoonMP.StaleGuard.Reset();

            // ── Схлопывание реплея (CollapsibleKey парсит числовой Type) ──
            VoxelTycoonMP.Net.HostPeerRegistry.Clear();
            VoxelTycoonMP.Net.HostPeerRegistry.Open(44, "Delta", "n5");
            VoxelTycoonMP.Net.HostPeerRegistry.EnqueueReplay(44, "{\"Type\":9,\"X\":1}");
            VoxelTycoonMP.Net.HostPeerRegistry.EnqueueReplay(44, "{\"Type\":9,\"X\":2}");
            VoxelTycoonMP.Net.HostPeerRegistry.EnqueueReplay(44, "{\"Type\":1,\"Z\":9}");
            VoxelTycoonMP.Net.HostPeerRegistry.EnqueueReplay(44, "{\"Type\":9,\"X\":3}");
            var delivered = new System.Collections.Generic.List<string>();
            int n = VoxelTycoonMP.Net.HostPeerRegistry.FlushReplay(44, (json, key) => delivered.Add(json));
            Check("REPLAY: 3 курсора схлопнуты + 1 чужой = 2 доставлено", n == 2 && delivered.Count == 2);
            Check("REPLAY: остался последний курсор и чужое сообщение",
                delivered.Any(j => j.Contains("\"X\":3")) && delivered.Any(j => j.Contains("\"Z\":9")));
            Check("REPLAY: устаревшие курсоры выброшены",
                delivered.All(j => !j.Contains("\"X\":1") && !j.Contains("\"X\":2")));
            VoxelTycoonMP.Net.HostPeerRegistry.Clear();
        }
        catch (System.Exception ex)
        {
            Fail("stale guard / replay collapse crashed: " + ex.Message);
        }
    }

    // Этап 1 (WorldStateSync): чтение Dictionary<ValueTuple,bool> через reflection
    // так, как это делает мод. KeyValuePair.Key/Value — свойства на Mono/.NET Framework
    // (в новых .NET — поля): проверяем, что field/property fallback читает корректно.
    // Аудит «10k ArgumentException»: FieldInfo от TimeSpanCounter<int> неприменим
    // к инстансу TimeSpanCounter<double> (разные закрытые генерик-типы). Проверяем
    // приём раздельных резолвов — ровно как теперь делает CounterSyncHelper.
    private static void CheckCounterCrossGenericSemantics()
    {
        try
        {
            var intField = typeof(VoxelTycoon.TimeSpanCounter<int>).GetField("_currentDay", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var doubleField = typeof(VoxelTycoon.TimeSpanCounter<double>).GetField("_currentDay", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Check("CS: поля _currentDay есть на обоих генерик-типах", intField != null && doubleField != null);
            var dbl = new VoxelTycoon.TimeSpanCounterDouble();
            bool crossThrew = false;
            try { intField.SetValue(dbl, 5); } catch (System.ArgumentException) { crossThrew = true; }
            Check("CS: кросс-генерик SetValue кидает ArgumentException (воспроизведение бага)", crossThrew);
            bool directOk = false;
            try { doubleField.SetValue(dbl, 7); directOk = (int)doubleField.GetValue(dbl) == 7; } catch { }
            Check("CS: резолв от TimeSpanCounter<double> применим к Double-счётчику", directOk);
        }
        catch (System.Exception ex)
        {
            Fail("counter cross-generic crashed: " + ex.Message);
        }
    }

    private static void CheckWorldStateReflectionSemantics()
    {
        try
        {
            var dict = new System.Collections.Generic.Dictionary<(int, int), bool>();
            dict[(7, 3)] = false;   // выключенная связь
            dict[(9, 12)] = true;   // включенная — не должна попасть в выборку
            var picked = new System.Collections.Generic.List<(int, int)>();
            foreach (object entry in (System.Collections.IEnumerable)dict)
            {
                object key = ReadMemberTest(entry, "Key");
                object value = ReadMemberTest(entry, "Value");
                if (key == null || value is bool b && b) continue;
                picked.Add(((int)ReadMemberTest(key, "Item1"), (int)ReadMemberTest(key, "Item2")));
            }
            Check("WSS: disabled-link reflection reads pair (7,3) only",
                picked.Count == 1 && picked[0].Item1 == 7 && picked[0].Item2 == 3);
        }
        catch (System.Exception ex)
        {
            Fail("world state reflection crashed: " + ex.Message);
        }
    }

    private static object ReadMemberTest(object obj, string name)
    {
        Type t = obj.GetType();
        FieldInfo field = t.GetField(name, BindingFlags.Public | BindingFlags.Instance);
        if (field != null) return field.GetValue(obj);
        PropertyInfo prop = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        return prop != null ? prop.GetValue(obj, null) : null;
    }

    private static void CheckMutationJournalSemantics()
    {
        // Без Open журнал пассивен: записи не ведутся.
        VoxelTycoonMP.MutationJournal.NoteMoney(100.0, 1);
        Check("journal: без Open записи не ведутся", !VoxelTycoonMP.MutationJournal.Usable);
        // Открыт → применим, пока нет непокрытых мутаций.
        VoxelTycoonMP.MutationJournal.Open();
        Check("journal: открыт — применим", VoxelTycoonMP.MutationJournal.Usable);
        VoxelTycoonMP.MutationJournal.NoteMoney(50.0, 2);
        VoxelTycoonMP.MutationJournal.NoteTerrain(3, 4, 7);
        Check("journal: покрытые мутации не ломают применимость", VoxelTycoonMP.MutationJournal.Usable);
        // Снос здания — не покрыто: откат невозможен.
        VoxelTycoonMP.MutationJournal.NoteRemovedBuilding(new VoxelTycoonMP.Net.BuildingRefDto { AssetId = 1 });
        Check("journal: снос здания = откат невозможен", !VoxelTycoonMP.MutationJournal.Usable);
        VoxelTycoonMP.MutationJournal.Close();
        Check("journal: закрыт — не применим", !VoxelTycoonMP.MutationJournal.Usable);
        // Повторное открытие сбрасывает неполноту.
        VoxelTycoonMP.MutationJournal.Open();
        Check("journal: повторное открытие чистое", VoxelTycoonMP.MutationJournal.Usable);
        // Аудит «128/5 откатов»: создание здания теперь ИНВЕРТИРУЕМО (Kind 4 +
        // встроенные пути Kind 1) и больше не роняет журнал
        VoxelTycoonMP.MutationJournal.NoteBuiltBuilding(
            new VoxelTycoonMP.Net.BuildingRefDto { AssetId = 5, X = 1, Y = 2, Z = 3, Rotation = 0 },
            new[] { new VoxelTycoonMP.Net.TrackSegmentDto { X = 1, Y = 2, Z = 3, AssetId = 7, Rotation = 0 } });
        Check("journal: создание здания с детьми не ломает применимость", VoxelTycoonMP.MutationJournal.Usable);
        VoxelTycoonMP.MutationJournal.NoteBuiltBuilding(new VoxelTycoonMP.Net.BuildingRefDto { AssetId = 6, X = 4, Y = 5, Z = 6, Rotation = 1 });
        Check("journal: создание здания без детей не ломает применимость", VoxelTycoonMP.MutationJournal.Usable);
        VoxelTycoonMP.MutationJournal.Close();
    }

    private static void CheckObjectVersionsSemantics()
    {
        VoxelTycoonMP.ObjectVersions.Clear();
        // Зона точки + пояс соседей (консервативно)
        var planned = VoxelTycoonMP.ObjectVersions.PlannedTouchedOf(new VoxelTycoonMP.Net.NetMessage
        {
            Type = VoxelTycoonMP.Net.MsgType.BuildIntent,
            X = 20,
            Z = 35,
            VehicleId = 7
        });
        Check("versions: зона с поясом соседей", planned.Contains("Z:1,2") && planned.Contains("Z:0,1") && planned.Contains("Z:2,3"));
        // v177: бескоординатные команды НЕ тянут зону msg.X/msg.Z (займ/фонд:
        // X=Z=0 давали ложную зону «0,0» и phantom needs-refresh после стройки
        // у начала карты)
        var zoneless = VoxelTycoonMP.ObjectVersions.PlannedTouchedOf(new VoxelTycoonMP.Net.NetMessage
        {
            Type = VoxelTycoonMP.Net.MsgType.LoanIntent,
            X = 0,
            Z = 0
        });
        Check("versions: бескоординатная команда не тянет зону (v177)", !zoneless.Contains("Z:0,0"));
        Check("versions: транспорт = расписание+состав", planned.Contains("S:7") && planned.Contains("C:7"));
        // Инкремент при успехе
        VoxelTycoonMP.ObjectVersions.Bump("S:7");
        Check("versions: инкремент", VoxelTycoonMP.ObjectVersions.Get("S:7") == 1UL);
        VoxelTycoonMP.ObjectVersions.Bump("S:7");
        Check("versions: повторный инкремент", VoxelTycoonMP.ObjectVersions.Get("S:7") == 2UL);
        Check("versions: отсутствие = 0", VoxelTycoonMP.ObjectVersions.Get("S:999") == 0UL);
        // NoteTouched ⊆ плановый (выход за набор = Failed)
        VoxelTycoonMP.MpOpContext.SetPlannedTouched(planned);
        VoxelTycoonMP.MpOpContext.BeginApply();
        VoxelTycoonMP.MpOpContext.NoteTouched("S:7");
        Check("versions: изменение в плановом наборе — ок", !VoxelTycoonMP.MpOpContext.PartialApply);
        VoxelTycoonMP.MpOpContext.NoteTouched("S:12345");
        Check("versions: выход за плановый набор = Failed", VoxelTycoonMP.MpOpContext.PartialApply);
        // Клиентский кэш
        VoxelTycoonMP.ObjectVersions.ClientApply(new string[2] { "Z:1,2", "S:7" }, new ulong[2] { 5UL, 2UL });
        Check("versions: клиентский кэш", VoxelTycoonMP.ObjectVersions.ClientGet("Z:1,2") == 5UL && VoxelTycoonMP.ObjectVersions.ClientGet("S:7") == 2UL);
        VoxelTycoonMP.ObjectVersions.Clear();
    }

    private static void CheckOperationStreamsSemantics()
    {
        VoxelTycoonMP.OperationStreams.OnWorldStarted();
        string ha = VoxelTycoonMP.OperationStreams.HashOf("{cmd:A}");
        string hb = VoxelTycoonMP.OperationStreams.HashOf("{cmd:B}");

        Check("opstream: no-stream до Hello", VoxelTycoonMP.OperationStreams.Begin(1, null, 1, ha, out _)
            == VoxelTycoonMP.OperationStreams.Verdict.NoStream);

        VoxelTycoonMP.OperationStreams.RegisterPeer(1, "nonce-1");
        long seq0 = VoxelTycoonMP.OperationStreams.WorldSeq;

        // 1) актуальная версия проходит; Begin РЕЗЕРВИРУЕТ номер (Tag во время
        // применения несёт настоящий номер), откат резерва — в Complete(false)
        long opSeq1;
        Check("opstream: актуальная версия проходит (stale до выделения номера)",
            VoxelTycoonMP.OperationStreams.Begin(1, "nonce-1", 1, ha, out opSeq1) == VoxelTycoonMP.OperationStreams.Verdict.Proceed);
        Check("opstream: Begin номер НЕ тратит (номер — только при успехе)",
            VoxelTycoonMP.OperationStreams.WorldSeq == seq0 && opSeq1 == 0);

        // 2) конкурентный дубль (та же, ещё выполняется) — Pending
        Check("opstream: конкурентный дубль Pending",
            VoxelTycoonMP.OperationStreams.Begin(1, "nonce-1", 1, ha, out _) == VoxelTycoonMP.OperationStreams.Verdict.DuplicatePending);

        long published;
        VoxelTycoonMP.OperationStreams.Complete(1, "nonce-1", 1, applied: true, out published);
        Check("opstream: номер публикуется при успехе", VoxelTycoonMP.OperationStreams.WorldSeq == seq0 + 1 && published == seq0 + 1);

        // 2b) отклонённая обработчиком — резерв ОТКАТЫВАЕТСЯ, номер не тратится
        VoxelTycoonMP.OperationStreams.Begin(1, "nonce-1", 2, ha, out _);
        long afterReject;
        VoxelTycoonMP.OperationStreams.Complete(1, "nonce-1", 2, applied: false, out afterReject);
        Check("opstream: отказ откатывает резерв номера",
            VoxelTycoonMP.OperationStreams.WorldSeq == seq0 + 1 && afterReject == seq0 + 1);

        // 2c) Failed с мутацией (tainted): ничего не опубликовано — номера НЕТ
        VoxelTycoonMP.OperationStreams.Begin(1, "nonce-1", 50, ha, out _);
        VoxelTycoonMP.OperationStreams.Complete(1, "nonce-1", 50, applied: false, out _);
        Check("opstream: Failed-с-мутацией номер НЕ получает (tainted)",
            VoxelTycoonMP.OperationStreams.WorldSeq == seq0 + 1);

        // 3) повтор применённой — DuplicateApplied с ЕЁ опубликованным номером
        long dupSeq;
        Check("opstream: повтор применённой = DuplicateApplied",
            VoxelTycoonMP.OperationStreams.Begin(1, "nonce-1", 1, ha, out dupSeq) == VoxelTycoonMP.OperationStreams.Verdict.DuplicateApplied);
        Check("opstream: дубликату возвращён ЕЁ номер операции", dupSeq == published);

        // 4) тот же OpSeq с другим содержимым — ContentMismatch
        Check("opstream: другой хэш при том же OpSeq = ContentMismatch",
            VoxelTycoonMP.OperationStreams.Begin(1, "nonce-1", 1, hb, out _) == VoxelTycoonMP.OperationStreams.Verdict.ContentMismatch);

        // 5) отклонённая остаётся отклонённой при повторе
        Check("opstream: повтор отклонённой = DuplicateRejected (не успех)",
            VoxelTycoonMP.OperationStreams.Begin(1, "nonce-1", 2, ha, out _) == VoxelTycoonMP.OperationStreams.Verdict.DuplicateRejected);

        // 6) внеочередное завершение: префикс непрерывен, дыра отвечает своей записью
        VoxelTycoonMP.OperationStreams.Begin(1, "nonce-1", 101, ha, out _);
        VoxelTycoonMP.OperationStreams.Complete(1, "nonce-1", 101, applied: true, out _);
        VoxelTycoonMP.OperationStreams.Begin(1, "nonce-1", 4, ha, out _);
        VoxelTycoonMP.OperationStreams.Complete(1, "nonce-1", 4, applied: true, out _);
        VoxelTycoonMP.OperationStreams.Begin(1, "nonce-1", 3, ha, out _);
        VoxelTycoonMP.OperationStreams.Complete(1, "nonce-1", 3, applied: true, out _);
        Check("opstream: №4 раньше №3 — из дыры отвечает индивидуальная запись",
            VoxelTycoonMP.OperationStreams.Begin(1, "nonce-1", 4, ha, out _) == VoxelTycoonMP.OperationStreams.Verdict.DuplicateApplied
            && VoxelTycoonMP.OperationStreams.Begin(1, "nonce-1", 3, ha, out _) == VoxelTycoonMP.OperationStreams.Verdict.DuplicateApplied);

        // 7) v176: expectedWorldSeq-арбитраж УДАЛЁН как мёртвый (клиенты всегда
        //    отправляли 0; needs-refresh по ObjectVersions закрывает задачу лучше).
        //    Прежние проверки StaleVersion/DuplicateStale сняты вместе с веткой —
        //    Verdict-значения остаются для CompleteExpired/легаси-записей.
        Check("opstream: v176 — арбитража expectedWorldSeq больше нет (Proceed без версии)",
            VoxelTycoonMP.OperationStreams.Begin(1, "nonce-1", 99, ha, out _) == VoxelTycoonMP.OperationStreams.Verdict.Proceed);

        // 7b) этап 3: Deferred — ожидание зависимости без двойного выполнения
        VoxelTycoonMP.OperationStreams.Begin(1, "nonce-1", 60, ha, out _);
        VoxelTycoonMP.OperationStreams.Defer(1, "nonce-1", 60);
        Check("opstream: Deferred-запись не выполняется повторно (DuplicatePending)",
            VoxelTycoonMP.OperationStreams.Begin(1, "nonce-1", 60, ha, out _) == VoxelTycoonMP.OperationStreams.Verdict.DuplicatePending);
        Check("opstream: RetryDeferred с тем же хэшем разрешает повтор",
            VoxelTycoonMP.OperationStreams.RetryDeferred(1, "nonce-1", 60, ha));
        Check("opstream: RetryDeferred с другим хэшем отклонён",
            !VoxelTycoonMP.OperationStreams.RetryDeferred(1, "nonce-1", 60, hb));
        VoxelTycoonMP.OperationStreams.Complete(1, "nonce-1", 60, applied: true, out _);
        Check("opstream: после успешного повтора запись терминальна (DuplicateApplied)",
            VoxelTycoonMP.OperationStreams.Begin(1, "nonce-1", 60, ha, out _) == VoxelTycoonMP.OperationStreams.Verdict.DuplicateApplied);

        // 7c) этап 3: TTL-финализация — терминальный отказ, не молчаливое удаление
        VoxelTycoonMP.OperationStreams.Begin(1, "nonce-1", 61, ha, out _);
        VoxelTycoonMP.OperationStreams.Defer(1, "nonce-1", 61);
        VoxelTycoonMP.OperationStreams.CompleteExpired(1, "nonce-1", 61);
        Check("opstream: истекшая в отложенных = терминальный отказ (DuplicateRejected)",
            VoxelTycoonMP.OperationStreams.Begin(1, "nonce-1", 61, ha, out _) == VoxelTycoonMP.OperationStreams.Verdict.DuplicateRejected);

        // 8) смена инстанса мира закрывает все потоки
        VoxelTycoonMP.OperationStreams.OnWorldStarted();
        Check("opstream: смена мира закрывает потоки",
            VoxelTycoonMP.OperationStreams.Begin(1, "nonce-1", 5, ha, out _) == VoxelTycoonMP.OperationStreams.Verdict.NoStream);

        // 9) после смены мира тот же nonce = новый поток; реконнект без смены возобновляет
        VoxelTycoonMP.OperationStreams.RegisterPeer(1, "nonce-1");
        Check("opstream: после смены мира тот же nonce = новый поток",
            VoxelTycoonMP.OperationStreams.Begin(1, "nonce-1", 1, ha, out _) == VoxelTycoonMP.OperationStreams.Verdict.Proceed);
        VoxelTycoonMP.OperationStreams.Complete(1, "nonce-1", 1, applied: true, out _);
        VoxelTycoonMP.OperationStreams.RegisterPeer(9, "nonce-1");
        Check("opstream: реконнект без смены мира возобновляет поток",
            VoxelTycoonMP.OperationStreams.Begin(9, "nonce-1", 1, ha, out _) == VoxelTycoonMP.OperationStreams.Verdict.DuplicateApplied);

        // 10) новый nonce — новый поток с 1
        VoxelTycoonMP.OperationStreams.OnWorldStarted();
        VoxelTycoonMP.OperationStreams.RegisterPeer(2, "nonce-2");
        Check("opstream: новый nonce = новый поток с 1",
            VoxelTycoonMP.OperationStreams.Begin(2, "nonce-2", 1, ha, out _) == VoxelTycoonMP.OperationStreams.Verdict.Proceed
            && VoxelTycoonMP.OperationStreams.PlayerIdOf(2) != 0);

        VoxelTycoonMP.OperationStreams.OnWorldStarted();
    }

    private static void Check(string what, bool condition)
    {
        if (condition)
        {
            Pass(what);
        }
        else
        {
            Fail(what);
        }
    }

    private static void CheckAmbiguousPatchTargets()
    {
        Assembly mod = typeof(VoxelTycoonMP.ModEntry).Assembly;
        int checkedCount = 0;
        foreach (Type patchClass in mod.GetTypes())
        {
            foreach (HarmonyPatch attr in patchClass.GetCustomAttributes<HarmonyPatch>(inherit: false))
            {
                HarmonyMethod info = attr.info;
                if (info?.declaringType == null || string.IsNullOrEmpty(info.methodName))
                {
                    continue;
                }
                if (info.argumentTypes != null)
                {
                    continue; // типы заданы явно -- неоднозначности быть не может
                }
                if (info.methodType == MethodType.Getter || info.methodType == MethodType.Setter)
                {
                    // Патч свойства: имя в атрибуте -- имя свойства, а не метода.
                    PropertyInfo prop = info.declaringType.GetProperty(info.methodName, All);
                    if (prop == null)
                    {
                        Fail($"patch target missing: свойство {info.declaringType.Name}.{info.methodName} (в {patchClass.Name})");
                    }
                    else if (info.methodType == MethodType.Setter && prop.GetSetMethod(true) == null)
                    {
                        Fail($"patch target missing: сеттер {info.declaringType.Name}.{info.methodName} (в {patchClass.Name})");
                    }
                    else if (info.methodType == MethodType.Getter && prop.GetGetMethod(true) == null)
                    {
                        // write-only свойство под геттер-патчем: Harmony цель не найдёт,
                        // патч молча не применится -- тот же класс потери, что и у сеттера
                        Fail($"patch target missing: геттер {info.declaringType.Name}.{info.methodName} (в {patchClass.Name})");
                    }
                    else
                    {
                        Pass($"{patchClass.Name} -> {info.declaringType.Name}.{info.methodName} (property) ок");
                    }
                    continue;
                }
                MethodInfo[] overloads = info.declaringType
                    .GetMethods(All)
                    .Where(m => m.Name == info.methodName)
                    .ToArray();
                checkedCount++;
                if (overloads.Length == 0)
                {
                    Fail($"patch target missing: {info.declaringType.Name}.{info.methodName} (в {patchClass.Name})");
                }
                else if (overloads.Length > 1)
                {
                    Fail($"AMBIGUOUS: {info.declaringType.Name}.{info.methodName} имеет {overloads.Length} перегрузок, "
                         + $"а {patchClass.Name} патчит без argumentTypes -- патч не применится");
                }
                else
                {
                    Pass($"{patchClass.Name} -> {info.declaringType.Name}.{info.methodName}() однозначен");
                }
            }
        }
        Console.WriteLine($"  (проверено патчей без явных типов аргументов: {checkedCount})");
    }

    // Параметр патча «___имя» — внедрённое поле целевого класса: Harmony снимает ровно три
    // подчёркивания и ищет поле «имя». Поля игры называются «_имя»: параметр «___имя» поля
    // не находил, и патч не применялся, а проверка целей смотрела только методы и свойства.
    // Теперь каждое внедрённое поле обязано существовать хотя бы в одном из патчимых классов
    private static void CheckInjectedPatchFields()
    {
        int checkedCount = 0;
        foreach (Type patchClass in VoxelTycoonMP.ModEntry.PatchClasses)
        {
            Type[] owners = patchClass.GetCustomAttributes<HarmonyPatch>(inherit: false)
                .Select(attr => attr.info?.declaringType)
                .Where(type => type != null)
                .Distinct()
                .ToArray();
            foreach (MethodInfo patch in patchClass.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                foreach (ParameterInfo parameter in patch.GetParameters())
                {
                    if (!parameter.Name.StartsWith("___", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    checkedCount++;
                    string fieldName = parameter.Name.Substring(3);
                    if (owners.Any(owner => owner.GetField(fieldName, All) != null))
                    {
                        Pass($"{patchClass.Name}.{patch.Name}: поле {fieldName} есть в цели");
                    }
                    else
                    {
                        Fail($"INJECTED FIELD MISSING: параметр {parameter.Name} в {patchClass.Name}.{patch.Name} — поля «{fieldName}» нет в "
                             + $"{string.Join("/", owners.Select(owner => owner.Name))}: патч не применится");
                    }
                }
            }
        }
        Console.WriteLine($"  (проверено внедрённых полей патчей: {checkedCount})");
    }

    private static void CheckMethod(Type type, string name, bool requirePublic = false)
    {
        MethodInfo[] methods = type.GetMethods(All).Where((MethodInfo m) => m.Name == name).ToArray();
        if (methods.Length == 0)
        {
            Fail($"method {type.Name}.{name}");
            return;
        }
        if (requirePublic && methods.All((MethodInfo m) => !m.IsPublic))
        {
            Fail($"public method {type.Name}.{name}");
            return;
        }
        Pass($"{type.Name}.{name}()");
    }

    private static void CheckField(Type type, string name)
    {
        if (type.GetField(name, All) == null)
        {
            Fail($"field {type.Name}.{name}");
        }
        else
        {
            Pass($"field {type.Name}.{name}");
        }
    }

    private static void CheckProperty(Type type, string name)
    {
        if (type.GetProperty(name, All) == null)
        {
            Fail($"property {type.Name}.{name}");
        }
        else
        {
            Pass($"property {type.Name}.{name}");
        }
    }

    private static void CheckEvent(Type type, string name)
    {
        if (type.GetEvent(name, All) == null)
        {
            Fail($"event {type.Name}.{name}");
        }
        else
        {
            Pass($"event {type.Name}.{name}");
        }
    }

    private static void Pass(string what)
    {
        Console.WriteLine("  PASS  " + what);
    }

    private static void Fail(string what)
    {
        _failures++;
        Console.WriteLine("  FAIL  " + what);
    }

    // ── Этап 2, SAVE-01: spike обязательного расширения мира (Mod.Read/Write) ──
    private static void RunExtensionSpike()
    {
        Console.WriteLine("EXT spike: Mod.Read/Write (SAVE-01)");
        try
        {
            // 1) Round-trip + БАЙТ-ТОЧНОСТЬ: маркер после блока читается ровно на месте —
            //    внутри пака моды идут подряд без рамок, перечитал/недочитал = сломал соседа.
            VoxelTycoonMP.Net.MultiplayerState.WorldInstanceId = "spikeworld0000000000000000000aa";
            byte[] framed;
            using (var ms = new System.IO.MemoryStream())
            {
                using (var w = new VoxelTycoon.Serialization.StateBinaryWriter(ms, leaveOpen: true))
                {
                    VoxelTycoonMP.WorldExtension.Write(w);
                    w.WriteInt(0xBEEF);
                }
                framed = ms.ToArray();
            }
            bool okRound, okMarker, okApply;
            using (var ms = new System.IO.MemoryStream(framed))
            {
                var r = new VoxelTycoon.Serialization.StateBinaryReader(ms, leaveOpen: true);
                VoxelTycoonMP.WorldExtension.Read(r);
                okRound = VoxelTycoonMP.WorldExtension.Pending.HasData
                    && VoxelTycoonMP.WorldExtension.Pending.WorldId == "spikeworld0000000000000000000aa"
                    && VoxelTycoonMP.WorldExtension.Pending.Mode == "coop";
                okMarker = r.ReadInt() == 0xBEEF;
                VoxelTycoonMP.WorldExtension.ApplyOnGameStarted();
                okApply = VoxelTycoonMP.Net.MultiplayerState.WorldInstanceId == "spikeworld0000000000000000000aa"
                    && VoxelTycoonMP.Net.MultiplayerState.LastCheckpointId != 0L;
            }
            Check("EXT round-trip fields", okRound);
            Check("EXT byte-exact consume (next-mod marker intact)", okMarker);
            Check("EXT apply inherits world identity", okApply);

            // 2) Неизвестная схема: payload скипается РОВНО по длине, дефолты.
            using (var ms = new System.IO.MemoryStream())
            {
                var w = new VoxelTycoon.Serialization.StateBinaryWriter(ms, leaveOpen: true);
                using (var payload = new System.IO.MemoryStream())
                {
                    var pw = new VoxelTycoon.Serialization.StateBinaryWriter(payload, leaveOpen: true);
                    pw.WriteInt(99);
                    pw.WriteBytes(new byte[] { 1, 2, 3, 4, 5 });
                    byte[] pbytes = payload.ToArray();
                    w.WriteInt(pbytes.Length);
                    w.WriteBytes(pbytes);
                }
                w.WriteInt(0xBEEF);
                ms.Position = 0;
                var r = new VoxelTycoon.Serialization.StateBinaryReader(ms, leaveOpen: true);
                VoxelTycoonMP.WorldExtension.Read(r);
                Check("EXT unknown schema -> defaults, no throw", !VoxelTycoonMP.WorldExtension.Pending.HasData);
                Check("EXT unknown schema byte-exact skip", r.ReadInt() == 0xBEEF);
            }

            // 3) Урезанный payload: [len=100][10 байт] — проглочено, дефолты.
            using (var ms = new System.IO.MemoryStream())
            {
                var w = new VoxelTycoon.Serialization.StateBinaryWriter(ms, leaveOpen: true);
                w.WriteInt(100);
                w.WriteBytes(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 });
                ms.Position = 0;
                var r = new VoxelTycoon.Serialization.StateBinaryReader(ms, leaveOpen: true);
                VoxelTycoonMP.WorldExtension.Read(r);
                Check("EXT truncated payload -> defaults, no crash", !VoxelTycoonMP.WorldExtension.Pending.HasData);
            }

            // 4) Пустой блок (легаси-сейв без секции): length<=0 — дефолты.
            using (var ms = new System.IO.MemoryStream())
            {
                var w = new VoxelTycoon.Serialization.StateBinaryWriter(ms, leaveOpen: true);
                w.WriteInt(0);
                ms.Position = 0;
                var r = new VoxelTycoon.Serialization.StateBinaryReader(ms, leaveOpen: true);
                VoxelTycoonMP.WorldExtension.Read(r);
                Check("EXT empty section -> defaults", !VoxelTycoonMP.WorldExtension.Pending.HasData);
            }
        }
        catch (System.Exception ex)
        {
            Fail("extension spike crashed: " + ex.Message);
        }
    }

    // ── C2: SharedState.GetOrCreate/Get — общие слоты для всех копий сборки ──
    private static void RunSharedStateTests()
    {
        Console.WriteLine("SHARED: SharedState.GetOrCreate/Get семантика");
        try
        {
            string key = "VTMP.Test.SharedQueue";
            VoxelTycoonMP.Net.SharedState.Set(key, null);
            var first = VoxelTycoonMP.Net.SharedState.GetOrCreate(key, () => new System.Collections.Concurrent.ConcurrentQueue<string>());
            var second = VoxelTycoonMP.Net.SharedState.GetOrCreate(key, () => new System.Collections.Concurrent.ConcurrentQueue<string>());
            // второй вызов с ДРУГОЙ фабрикой обязан вернуть тот же объект — иначе две копии
            // сборки создали бы по очереди и одна затёрла бы сообщения другой
            Check("SHARED GetOrCreate по одному ключу — один объект", !ReferenceEquals(first, null) && ReferenceEquals(first, second));
            string gateKey = "VTMP.Test.Gate";
            VoxelTycoonMP.Net.SharedState.Set(gateKey, null);
            Check("SHARED Gate по одному ключу — один объект",
                ReferenceEquals(VoxelTycoonMP.Net.SharedState.Gate(gateKey), VoxelTycoonMP.Net.SharedState.Gate(gateKey)));
            VoxelTycoonMP.Net.SharedState.Set(key, null);
            VoxelTycoonMP.Net.SharedState.Set(gateKey, null);
        }
        catch (Exception ex)
        {
            Fail("SHARED crashed: " + ex.Message);
        }
    }

    // ── Этап 2Б: HostPeerRegistry — per-peer контекст входа ──
    private static void RunPeerRegistryTests()
    {
        Console.WriteLine("REG: HostPeerRegistry per-peer semantics");
        try
        {
            VoxelTycoonMP.Net.HostPeerRegistry.Clear();

            // 1) Изоляция параллельных входов: очереди независимы.
            VoxelTycoonMP.Net.HostPeerRegistry.Open(11, "Alpha", "n1");
            VoxelTycoonMP.Net.HostPeerRegistry.Open(22, "Beta", "n2");
            VoxelTycoonMP.Net.HostPeerRegistry.EnqueueReplay(11, "e1");
            VoxelTycoonMP.Net.HostPeerRegistry.EnqueueReplay(11, "e2");
            var delivered = new System.Collections.Generic.List<string>();
            int toA = VoxelTycoonMP.Net.HostPeerRegistry.FlushReplay(11, (json, key) => { delivered.Add(key + ":" + json); });
            int toB = VoxelTycoonMP.Net.HostPeerRegistry.FlushReplay(22, (json, key) => { delivered.Add(key + ":" + json); });
            Check("REG parallel joins isolated (A got 2, B got 0)", toA == 2 && toB == 0 && delivered.Count == 2);

            // 2) Барьер: MarkReady(11) — 11 больше не loading, 22 ещё да.
            VoxelTycoonMP.Net.HostPeerRegistry.MarkReady(11, out _);
            var loading = VoxelTycoonMP.Net.HostPeerRegistry.LoadingPeerKeys();
            Check("REG ready barrier flips only that peer", loading.Count == 1 && loading[0] == 22);

            // 3) Реконнект того же ключа = НОВАЯ попытка: старая очередь умирает.
            VoxelTycoonMP.Net.HostPeerRegistry.EnqueueReplay(22, "stale");
            VoxelTycoonMP.Net.HostPeerRegistry.Open(22, "Beta2", "n3");
            int afterReopen = VoxelTycoonMP.Net.HostPeerRegistry.FlushReplay(22, (json, key) => { });
            Check("REG reconnect discards old attempt queue", afterReopen == 0
                && VoxelTycoonMP.Net.HostPeerRegistry.Find(22).PlayerName == "Beta2");

            // 4) Remove уменьшает грузящихся; Clear всё.
            Check("REG remove reports remaining", VoxelTycoonMP.Net.HostPeerRegistry.Remove(22) == 0);
            VoxelTycoonMP.Net.HostPeerRegistry.Open(33, "Gamma", "n4");
            Check("REG any loading true with new peer", VoxelTycoonMP.Net.HostPeerRegistry.AnyLoading());
            VoxelTycoonMP.Net.HostPeerRegistry.Clear();
            Check("REG clear empties registry", !VoxelTycoonMP.Net.HostPeerRegistry.AnyLoading()
                && VoxelTycoonMP.Net.HostPeerRegistry.Find(33) == null);
        }
        catch (System.Exception ex)
        {
            Fail("peer registry crashed: " + ex.Message);
        }
    }
}
