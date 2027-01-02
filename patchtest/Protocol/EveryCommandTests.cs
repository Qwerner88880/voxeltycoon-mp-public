using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Cities;
using VoxelTycoon.Deposits;
using VoxelTycoon.Researches;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Каждая команда протокола идёт настоящим путём хоста: открытие операции, права, обработчик, закрытие, ответ.
// Здесь проверяются запрет по правам и цель, которой уже нет; удачные команды — в EveryCommandTests.Effects.cs.
internal static partial class EveryCommandTests
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;
    private const int Peer = 88201;
    private const string Nonce = "every-command";
    private const string Guid = "guest-company-guid";
    private const double Money = 5_000_000;

    private static readonly ConcurrentQueue<Outgoing> Sent = new();
    private static readonly BuildingRefDto Gone = new() { AssetId = 77, X = 4, Y = 1, Z = 9 };
    private static HostBench _bench;
    private static Company _company;
    private static int _failed;

    // null вместо причины — обработчик без самой игры не дойдёт до решения; почему — в simtest/Coverage/commands.json
    private const string Waits = "ждёт цель";
    private const string Nothing = "уже сделано";
    private const string Plan = "ответ отдельным сообщением";

    private static readonly Dictionary<MsgType, (NetMessage Message, string Reason)> Stale = new()
    {
        [MsgType.BuildIntent] = (new NetMessage { AssetId = 77, X = 4, Y = 1, Z = 9 }, "apply_error"),
        [MsgType.TrackBuildConfirmed] = (new NetMessage { RemovedSegments = new[] { new TrackSegmentDto { AssetId = 77, X = 4, Y = 1, Z = 9 } } }, Nothing),
        [MsgType.DemolishConfirmed] = (new NetMessage { Obstacles = new[] { Gone } }, Nothing),
        [MsgType.VehiclePurchaseIntent] = (new NetMessage { DepotRef = Gone, Vehicle = new VehicleDto { Name = "car" } }, "purchase_failed"),
        [MsgType.VehicleEditIntent] = (new NetMessage { Vehicle = new VehicleDto { Id = 404 } }, "consist_edit_failed"),
        [MsgType.RouteEditIntent] = (new NetMessage { Route = new RouteDto { Id = 404, Name = "x" } }, "route_rename_target_missing"),
        [MsgType.SignalSyncMsg] = (new NetMessage { SignalConnection = new TrackRefDto(), SignalAssetId = 5 }, null),
        [MsgType.WireSyncMsg] = (new NetMessage { WireA = new[] { Gone }, WireB = new[] { Gone } }, Waits),
        [MsgType.RouteUnlinkIntent] = (new NetMessage { VehicleId = 404 }, "vehicle_not_found"),
        [MsgType.LabResearchIntent] = (new NetMessage { LabRef = Gone, ResearchId = 3 }, "no_lab"),
        [MsgType.RegionUnlockIntent] = (new NetMessage { RegionId = 404 }, "no_region"),
        [MsgType.TerrainEditIntent] = (new NetMessage { FlattenTargets = Array.Empty<int>() }, "terrain_intent_empty"),
        [MsgType.RailElectrificationIntent] = (new NetMessage { RailRefs = new[] { Gone }, ElectrificationMode = 1 }, Waits),
        [MsgType.ConveyorFlipIntent] = (new NetMessage { FlipStates = new[] { new FlipStateDto { Ref = Gone, PathFlips = new[] { true } } } }, Waits),
        [MsgType.TNTIntent] = (new NetMessage { X = 4, Y = 1, Z = 9, BuildPrice = 3 }, null),
        [MsgType.VehicleSetEnabledIntent] = (new NetMessage { VehicleId = 404 }, "vehicle_enable_failed"),
        [MsgType.LoanIntent] = (new NetMessage { BuildPrice = 0, ResearchId = 1 }, "loan_limit_reached"),
        [MsgType.DeviceRecipeIntent] = (At(new NetMessage { ResearchId = 3 }), "device_not_found"),
        [MsgType.DeviceEnabledIntent] = (At(new NetMessage { VehicleEnabled = true }), "device_not_found"),
        [MsgType.DeviceSwapIntent] = (At(new NetMessage()), "device_not_found"),
        [MsgType.FilterIntent] = (At(new NetMessage { CargoItemId = 3 }), "device_not_found"),
        [MsgType.MineEnabledIntent] = (At(new NetMessage { VehicleEnabled = true }), "device_not_found"),
        [MsgType.StorageItemIntent] = (At(new NetMessage { CargoItemId = 3 }), "device_not_found"),
        [MsgType.RemovalAnalysisRequest] = (new NetMessage { RequestId = 1, RemovalKind = 1, PayloadJson = "{}" }, Plan),
        [MsgType.RemovalConfirm] = (new NetMessage { RequestId = 2, PlanId = 404 }, Plan),
        [MsgType.RemovalCancel] = (new NetMessage { RequestId = 3, PlanId = 404 }, Nothing),
        [MsgType.RemovalStatusRequest] = (new NetMessage { RequestId = 4 }, Plan),
        [MsgType.VehicleTowIntent] = (new NetMessage { VehicleId = 404, DepotRef = Gone }, "tow_vehicle_not_found"),
        [MsgType.CityFundIntent] = (new NetMessage { CityId = 404 }, "city_not_found"),
        [MsgType.StorageLinkIntent] = (new NetMessage { SourceNodeId = 404, TargetNodeId = 405, LinkEnabled = true }, "storage_node_not_found"),
        [MsgType.HqUpgradeIntent] = (new NetMessage { HqCompanyId = 1 }, "no_company_assignment"),
        [MsgType.ReplacementSettingsIntent] = (new NetMessage { CompanyGuid = "someone-else" }, "no_rights_other_company"),
        [MsgType.VehicleUnitStorageIntent] = (new NetMessage { VehicleId = 404, UnitIndex = 2, CargoItemId = 3 }, "vehicle_not_found"),
        [MsgType.DepositSlotIntent] = (new NetMessage { DepositSlotDepositId = 404 }, "deposit_gone"),
        [MsgType.ContractIntent] = (new NetMessage { ContractAction = ContractSync.ActionTerminate, ContractId = 404 }, "contract_not_found"),
        [MsgType.RenameIntent] = (new NetMessage { RenameBuilding = Gone, RenameName = "x" }, Waits),
    };

    private static NetMessage At(NetMessage message)
    {
        (message.AssetId, message.X, message.Y, message.Z) = (Gone.AssetId, Gone.X, Gone.Y, Gone.Z);
        return message;
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- Every command through the real handlers --");
        var floodClock = TrackFloodGuard.Clock;
        var throttleClock = HostRequestThrottle.Clock;
        TrackFloodGuard.Clock = HostRequestThrottle.Clock = () => 100f;
        try
        {
            using var bench = new HostBench(Sent, Peer);
            _bench = bench;
            var commands = Enum.GetValues<MsgType>().Where(MessageClassification.IsCommand).ToHashSet();
            Check($"every command of the protocol is here ({commands.Count})", commands.SetEquals(Stale.Keys));
            foreach (var type in commands)
            {
                Forbidden(type);
                TargetGone(type);
            }
            Effects();
        }
        catch (Exception ex)
        {
            Check("the suite does not crash: " + ex, false);
        }
        finally
        {
            EconRegionLabTests.Cleanup();
            (TrackFloodGuard.Clock, HostRequestThrottle.Clock) = (floodClock, throttleClock);
        }
        return _failed == 0 ? 0 : 1;
    }

    private static void Check(string name, bool ok)
    {
        if (!ok) _failed++;
        Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  CMD {name}");
    }

    private static void World(bool coop = false)
    {
        EconRegionLabTests.Cleanup();
        EconRegionLabTests.InstallMoneyWorld(1.0, (1, Guid, Money), (2, Customer, 0));
        if (coop)
        {
            CompanyRegistry.LoadFrom(new List<CompanyRecord> { new() { Guid = Guid, CompanyId = 1, Name = Guid, IsMain = true } }, new List<PlayerBinding>(), "coop");
        }
        _company = CompanyResolver.Resolve(1);
        EmptyWorld.Install<BuildingManager>();
        EmptyWorld.Install<VehicleManager>();
        EmptyWorld.Install<TrackUnitManager>();
        var routes = EmptyWorld.Install<VehicleRouteManager>();
        Set(routes, "<Routes>k__BackingField", new ImmutableList<VehicleRoute>(new List<VehicleRoute>()));
        EmptyWorld.Install<BuildingRecipeManager>();
        EmptyWorld.Install<VehicleReplacementManager>();
        EmptyWorld.Install<RailManager>();
        EmptyWorld.Install<RoadManager>();
        EmptyWorld.Install<RegionManager>();
        EmptyWorld.Install<CityManager>();
        EmptyWorld.Install<DepositManager>();
        EmptyWorld.Install<StorageNetworkManager>();
        EmptyWorld.Install<ResearchManager>();
        EconomyRouter.Clear();
        DepositClaims.Clear();
        ContractRegistry.ResetForTest();
        ContractRegistry.NowProvider = () => 10.0;
        OperationStreams.OnWorldStarted();
        HostPeerRegistry.Clear();
        HostPeerRegistry.Open(Peer, "Guest", Nonce);
        HostPeerRegistry.SetPhase(Peer, HostPeerPhase.Ready);
        HostPeerRegistry.MarkReady(Peer, out _);
        HostPeerRegistry.Find(Peer).CompanyGuid = Guid;
        OperationStreams.RegisterPeer(Peer, Nonce);
        _bench.ClearCommands();
    }

    private sealed class Answer
    {
        public bool Ran;
        public int Code = -1;
        public string Reason;
        public ApplyResult Result;
        public NetMessage[] Messages = Array.Empty<NetMessage>();

        public override string ToString() => $"ran={Ran} code={Code} reason={Reason} result={Result} sent=[{string.Join(",", Messages.Select(m => m.Type))}]";
    }

    // Один проход команды так, как её проводит хост, включая ответ гостю
    private static Answer Send(NetMessage message, long opSeq = 1)
    {
        while (Sent.TryDequeue(out _)) { }
        string json = MpJson.Serialize(message);
        message.JoinNonce = Nonce;
        message.OpSeq = opSeq;
        var answer = new Answer();
        if ((bool)Host("BeginHostOperation", null, message, Peer, json))
        {
            answer.Ran = true;
            bool handled = true;
            try
            {
                Host("Handle", _bench.Instance, message, Peer);
            }
            catch (TargetInvocationException ex)
            {
                handled = false;
                Console.WriteLine($"        {message.Type}: {ex.InnerException?.GetType().Name}: {ex.InnerException}");
            }
            answer.Result = MpOpContext.ResolveResult(handled);
            answer.Reason = MpOpContext.PartialReason ?? MpOpContext.RejectReason;
            try
            {
                Host("CompleteHostOperation", null, message, Peer, json, handled);
            }
            catch (TargetInvocationException) when (MpTaint.Active)
            {
                // загрузка последнего сохранения началась, а показать надпись и загрузить мир без игры нечем
                return answer;
            }
        }
        var received = new List<NetMessage>();
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (received.All(m => m.Type != MsgType.OperationResult) && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(2);
            while (Sent.TryDequeue(out var next)) received.Add(next.Peer == Peer ? next.Message : throw new InvalidOperationException($"{next.Message.Type} went to peer {next.Peer}"));
        }
        answer.Messages = received.ToArray();
        answer.Code = received.FirstOrDefault(m => m.Type == MsgType.OperationResult)?.ResultCode ?? -1;
        return answer;
    }

    private static object Host(string method, object target, params object[] arguments)
    {
        return typeof(ModEntry).GetMethod(method, Any, arguments.Select(a => a.GetType()).ToArray()).Invoke(target, arguments);
    }

    private static NetMessage Copy(MsgType type)
    {
        var copy = MpJson.Deserialize<NetMessage>(MpJson.Serialize(Stale[type].Message));
        copy.Type = type;
        return copy;
    }

    // ничего не купилось, не записалось и не разошлось по гостям
    private static bool Untouched(Answer answer)
    {
        return _company.Money == Money && _company.LoanCount == 0 && OperationStreams.WorldSeq == 0 && _bench.Committed.Count == 0
            && !MpTaint.Active && answer.Messages.All(m => m.Type == MsgType.OperationResult);
    }

    private static void Forbidden(MsgType type)
    {
        var permission = MessageClassification.PermissionOf(type);
        if (permission == MsgRequiredPermission.None) return;
        World();
        var right = typeof(Permissions).GetField(permission.ToString());
        right.SetValue(null, false);
        try
        {
            var answer = Send(Copy(type));
            Check($"{type}: without the right {permission} it is refused before the handler",
                answer.Code == NetSession.OpResultCodes.Rejected && answer.Reason?.StartsWith("no_rights_") == true && Untouched(answer));
        }
        finally
        {
            right.SetValue(null, true);
        }
    }

    private static void TargetGone(MsgType type)
    {
        string expected = Stale[type].Reason;
        World();
        var answer = Send(Copy(type));
        if (expected == null)
        {
            Console.WriteLine($"        {type}: only the game can answer ({answer})");
            return;
        }
        if (expected == Waits)
        {
            // срок ожидания и отказ после него проверяют --deferred-gate и --deferred-quota
            Check($"{type}: a target that is not there yet makes the command wait", answer.Ran && answer.Result == ApplyResult.Deferred && Untouched(answer));
            return;
        }
        var again = Send(Copy(type));
        if (expected is Nothing or Plan)
        {
            var plan = answer.Messages.FirstOrDefault(m => m.Type == MsgType.RemovalPlan);
            Check($"{type}: a target that is gone changes nothing, the repeat is not run ({answer})",
                answer.Ran && answer.Code == NetSession.OpResultCodes.Ok && _company.Money == Money && !MpTaint.Active && !again.Ran && again.Code == answer.Code
                && answer.Messages.All(m => m.Type is MsgType.OperationResult or MsgType.RemovalPlan) && plan != null == (expected == Plan));
            return;
        }
        Check($"{type}: a target that is gone is refused, the repeat gets the same answer ({answer.Reason})",
            answer.Ran && answer.Code == NetSession.OpResultCodes.Rejected && answer.Reason == expected && Untouched(answer) && !again.Ran && again.Code == answer.Code);
    }
}
