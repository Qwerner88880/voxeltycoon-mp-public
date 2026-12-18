using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Behavioral checks against the production replay implementation.
// A failed invariant remains a failing test until the implementation is fixed.
internal static class SyncAuditTests
{
    private static int _failed;

    public static int Run()
    {
        _failed = 0;
        try
        {
            var cities = Replay(City(101, 1000, 1), City(202, 2000, 2));
            Check("replay preserves disjoint city deltas",
                cities.SelectMany(x => x.CityIds ?? Array.Empty<int>()).OrderBy(x => x)
                    .SequenceEqual(new[] { 101, 202 }));

            var players = Replay(
                new NetMessage { Type = MsgType.CursorPosition, ActorPlayerId = 1, PlayerName = "A", X = 10 },
                new NetMessage { Type = MsgType.CursorPosition, ActorPlayerId = 2, PlayerName = "B", X = 20 });
            Check("replay preserves distinct player cursors",
                players.Select(x => x.ActorPlayerId).OrderBy(x => x).SequenceEqual(new[] { 1, 2 }));

            var sameCity = Replay(City(101, 1000, 1), City(101, 1100, 2));
            Check("replay leaves newest value for same city", sameCity.Last().CityPopulations[0] == 1100);

            var commands = Replay(
                new NetMessage { Type = MsgType.BuildConfirmed, OperationId = 10 },
                new NetMessage { Type = MsgType.BuildConfirmed, OperationId = 11 });
            Check("replay preserves command order",
                commands.Select(x => x.OperationId).SequenceEqual(new long[] { 10, 11 }));

            HostPeerRegistry.Clear();
            HostPeerRegistry.Open(9001, "audit", "audit-nonce");
            for (int i = 0; i < 3; i++)
                HostPeerRegistry.EnqueueReplay(9001, JsonConvert.SerializeObject(
                    new NetMessage { Type = MsgType.BuildConfirmed, OperationId = i }));
            var partial = new List<string>();
            int count = HostPeerRegistry.FlushReplay(9001, (json, _) => partial.Add(json), 1);
            Check("flush obeys message count and retains remainder",
                count == 1 && partial.Count == 1 && HostPeerRegistry.HasReplayRemaining(9001));
            // R04 ПОЛНЫЙ сценарий (headless через тест-швы): применённая выключенная
            // связь -> хост включил (desired пуст) -> узел был недоступен -> узел
            // зарегистрирован -> связь фактически включена, applied очищен.
            {
                VoxelTycoonMP.WorldStateSync.Reset();
                var nodes = new System.Collections.Generic.Dictionary<int, FakeNode>();
                var appliedCalls = new System.Collections.Generic.List<(int, int, bool)>();
                VoxelTycoonMP.WorldStateSync.TestNodeLookup = id =>
                    nodes.TryGetValue(id, out var n) ? n : null;
                VoxelTycoonMP.WorldStateSync.TestLinkApply = (a, b, en) =>
                    appliedCalls.Add((a.NodeId, b.NodeId, en));
                try
                {
                    long link = ((long)(uint)5 << 32) | (uint)6;
                    VoxelTycoonMP.WorldStateSync.TestSeedApplied(link); // была применена (выключена)
                    // Хост включил всё: desired = пусто. Узлы 5,6 ещё не существуют:
                    VoxelTycoonMP.WorldStateSync.ApplyLinksPublic(new int[0]);
                    Check("R04: enable skipped while nodes absent (stays applied)",
                        VoxelTycoonMP.WorldStateSync.TestAppliedSnapshot().Count == 1
                        && appliedCalls.Count == 0);
                    // Узлы появились (регистрация):
                    nodes[5] = new FakeNode(5);
                    nodes[6] = new FakeNode(6);
                    VoxelTycoonMP.WorldStateSync.OnNodeRegistered();
                    Check("R04: node registration re-enables applied link and clears applied",
                        appliedCalls.Count == 1 && appliedCalls[0] == (5, 6, true)
                        && VoxelTycoonMP.WorldStateSync.TestAppliedSnapshot().Count == 0);
                }
                finally
                {
                    VoxelTycoonMP.WorldStateSync.TestNodeLookup = null;
                    VoxelTycoonMP.WorldStateSync.TestLinkApply = null;
                    VoxelTycoonMP.WorldStateSync.Reset();
                }
            }

            // R05-остаток: blocking-отправка без sender = исключение, не успех
            bool threwPeerGone = false;
            try
            {
                // peerKey 99999 не регистрировался — PeerSenders его не содержит
                NetSession.SendReliableWithRetry(99999, 1, new byte[] { 1 }, blocking: true, context: "audit-peer-gone");
            }
            catch (Exception)
            {
                threwPeerGone = true;
            }
            Check("blocking send without sender reports failure", threwPeerGone);

            // R05-гонка: барьерный тест (headless, без Unity) — управляемый
            // sender + два события дают обе последовательности отмены/отправки.
            {
                var entered = new System.Threading.ManualResetEventSlim(false);
                var release = new System.Threading.ManualResetEventSlim(false);
                bool sendCalled = false;
                object[] workerItem = new object[]
                {
                    1, (byte)1, new byte[0], null, new Exception[1], "barrier", -1,
                    (object)new System.Threading.ManualResetEventSlim(false),
                    new int[1]
                };
                System.Threading.Thread worker = new System.Threading.Thread(() =>
                {
                    // воркер-эквивалент OutboxWorkerLoop: атомарный захват Sending
                    if (!NetSession.ItemTryStartSending(workerItem)) return; // Cancelled — без отправки
                    entered.Set();          // барьер: Sending захвачен, send ещё не зван
                    release.Wait(10_000);   // ждём разрешения главной нити
                    sendCalled = true;      // send выполнен
                });
                worker.Start();
                entered.Wait(10_000);       // воркер в Sending, стоит на барьере
                // Отмена ПОСЛЕ Sending обязана провалиться (исход Unknown у вызывающего)
                bool cancelA = NetSession.ItemTryCancel(workerItem);
                release.Set();
                worker.Join(10_000);
                Check("R05 race: cancel after Sending fails, send proceeds (unknown path)",
                    !cancelA && sendCalled);

                // Обратная последовательность: отмена из Queued побеждает,
                // последующий захват Sending невозможен — отправка не начнётся
                object[] queuedItem = new object[]
                {
                    1, (byte)1, new byte[0], null, new Exception[1], "barrier-b", -1,
                    (object)new System.Threading.ManualResetEventSlim(false),
                    new int[1]
                };
                bool cancelB = NetSession.ItemTryCancel(queuedItem);
                bool startB = NetSession.ItemTryStartSending(queuedItem);
                Check("R05 race: cancel from Queued wins, send never starts",
                    cancelB && !startB);
            }

        }
        finally
        {
            HostPeerRegistry.Clear();
        }
        Console.WriteLine("SYNC AUDIT: " + _failed + " failures");
        return _failed == 0 ? 0 : 1;
    }

    private static NetMessage City(int id, int population, long seq) => new NetMessage
    {
        Type = MsgType.CitySync,
        CityIds = new[] { id },
        CityPopulations = new[] { population },
        CityDemandSatisfactions = new[] { 0.5f },
        CityPassengerSatisfactions = new[] { 0.5f },
        WorldInstanceId = "audit-world",
        CaptureSeq = seq
    };

    private static List<NetMessage> Replay(params NetMessage[] messages)
    {
        HostPeerRegistry.Clear();
        HostPeerRegistry.Open(9001, "audit", "audit-nonce");
        foreach (var message in messages)
            HostPeerRegistry.EnqueueReplay(9001, JsonConvert.SerializeObject(message));
        var result = new List<NetMessage>();
        HostPeerRegistry.FlushReplay(9001,
            (json, _) => result.Add(JsonConvert.DeserializeObject<NetMessage>(json)));
        return result;
    }

    private static void Check(string name, bool passed)
    {
        Console.WriteLine((passed ? "PASS " : "FAIL ") + name);
        if (!passed) _failed++;
    }

    /// <summary>Минимальная реализация игрового интерфейса для headless-теста R04.</summary>
    private sealed class FakeNode : VoxelTycoon.IStorageNetworkNode
    {
        public int NodeId { get; }
        public FakeNode(int id) { NodeId = id; }
        public VoxelTycoon.Buildings.Building Building => null;
        public VoxelTycoon.StorageNetworkLayer Layer => VoxelTycoon.StorageNetworkLayer.None;
        public void GetAcceptedItems(System.Collections.Generic.List<VoxelTycoon.Item> result) { }
        public void GetAvailableItems(System.Collections.Generic.List<VoxelTycoon.CargoGroup> result) { }
        public void GetConnectedNodes(System.Collections.Generic.List<VoxelTycoon.IStorageNetworkNode> targetNodes, System.Collections.Generic.List<VoxelTycoon.IStorageNetworkNode> sourceNodes) { }
        public void GetStorages(System.Collections.Generic.List<VoxelTycoon.IStorage> result) { }
    }
}