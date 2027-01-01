using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Искусственный сбой на каждом шаге закрытия операции: мир, записанный исход, журнал и ответ гостю обязаны
// сойтись, а повтор той же команды — получить тот же ответ. Проверяются оба пути: команда сразу и отложенная.
internal static class OperationFaultTests
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;
    private const int PeerKey = 88031;
    private const int BrokenPeer = 88032;
    private const int SecondPeer = 88033;
    private const string Nonce = "operation-fault-test";
    private const string Json = "{\"fault\":1}";
    private const long Seq = 1;
    private const float Now = 100f;

    private static readonly ConcurrentQueue<NetMessage> Sent = new();
    private static int _failed;

    private static CommandPipeline.State _steps => ((SessionData<CommandPipeline.State>)typeof(CommandPipeline)
        .GetField("Session", Any).GetValue(null)).Current;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    // гость бросил команду 3, а 1200 пока выполняется: учёт должен пройти мимо первой и не тронуть вторую
    private static void AbandonedNumber()
    {
        const int peer = 88120;
        const string nonce = "abandoned-number-nonce";
        OperationStreams.RegisterPeer(peer, nonce, 7UL, "abandoned-number-guid");
        void Do(long seq, bool complete = true)
        {
            OperationStreams.Begin(peer, nonce, seq, "h" + seq, out _);
            if (complete) OperationStreams.Complete(peer, nonce, seq, true, out _);
        }
        for (long seq = 1; seq <= 1500; seq++)
        {
            if (seq == 3) OperationStreams.Begin(peer, nonce, seq, "h3", out _);
            if (seq == 3) OperationStreams.ForgetOp(peer, nonce, seq);
            else Do(seq, seq != 1200);
        }
        Check("a number the guest gave up does not stop the cleanup", OperationStreams.Begin(peer, nonce, 10, "h10", out _) == OperationStreams.Verdict.NoRecord);
        for (long seq = 1501; seq <= 4000; seq++) Do(seq);
        Check("a very late repeat of the given up number is not applied",
            OperationStreams.Begin(peer, nonce, 3, "h3", out _) == OperationStreams.Verdict.NoRecord
            && CommandPipeline.AckCodeOf(OperationStreams.Verdict.NoRecord) == NetSession.OpResultCodes.NoStream);
        Check("a command still running is not skipped", OperationStreams.Begin(peer, nonce, 1200, "h1200", out _) == OperationStreams.Verdict.DuplicatePending);
        Check("a recent command is still known", OperationStreams.Begin(peer, nonce, 3990, "h3990", out _) == OperationStreams.Verdict.DuplicateApplied);
        OperationStreams.Complete(peer, nonce, 1200, true, out _);
        for (long seq = 4001; seq <= 4200; seq++) Do(seq);
        int kept = OperationStreams.ForgetPeer(peer);
        Check($"old records are dropped once it is done ({kept})", kept <= 1100);
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- Faults while closing an operation --");
        AbandonedNumber();
        var mod = typeof(ModEntry);
        var instanceField = mod.GetField("_instance", Any);
        var lastRetryField = mod.GetField("_lastDeferredCommandRetry", Any);
        var running = typeof(OpJournal).GetField("_running", Any);
        var journalPath = typeof(OpJournal).GetField("_journalPath", Any);
        var committed = (IList)typeof(OpJournal).GetField("_committed", Any).GetValue(null);
        object savedInstance = instanceField.GetValue(null), savedLastRetry = lastRetryField.GetValue(null);
        object savedRunning = running.GetValue(null), savedPath = journalPath.GetValue(null);
        var savedCommitted = committed.Cast<object>().ToArray();
        var savedQueue = HostDeferredCommands.Queue.ToArray();
        var savedNet = ModEntry.Net;
        string savedWorld = MultiplayerState.WorldInstanceId;
        bool savedJoinReplay = MultiplayerState.JoinReplay, savedReplaying = ModEntry.ReplayingJournal;
        bool savedHost = SharedState.Get<bool>("VTMP.IsHost"), savedActive = SharedState.Get<bool>("VTMP.IsActive");
        var (savedRole, savedState) = (SessionController.Role, SessionController.State);
        NetSession.PeerSenders.TryRemove(PeerKey, out var savedSender);
        try
        {
            NetSession.StopOutbox();
            NetSession.PeerSenders[PeerKey] = (_, payload) => Sent.Enqueue(JsonConvert.DeserializeObject<NetMessage>(Encoding.UTF8.GetString(payload)));
            NetSession.PeerSenders[BrokenPeer] = (_, _) => throw new InvalidOperationException("fault injection: peer");
            SharedState.Set("VTMP.IsHost", true);
            SharedState.Set("VTMP.IsActive", true);
            ModEntry.Net = new NetSession();
            MultiplayerState.JoinReplay = false;
            MultiplayerState.WorldInstanceId = null;
            ModEntry.ReplayingJournal = false;
            journalPath.SetValue(null, null);
            SessionController.Transition(SessionRole.Host, SessionState.Hosting, "operation-fault-test");
            var instance = (ModEntry)RuntimeHelpers.GetUninitializedObject(mod);
            instanceField.SetValue(null, instance);

            foreach (bool deferred in new[] { false, true })
            {
                foreach (string fault in new[] { "none", "handler", "complete", "complete_inside", "journal", "journal_done", "publish", "publish_twice", "bad_frame", "bad_peer", "publish_done" })
                {
                    committed.Clear();
                    running.SetValue(null, 1);
                    HostDeferredCommands.Queue.Clear();
                    lastRetryField.SetValue(null, 0f);
                    RunCase(instance, deferred, fault, committed);
                }
            }
            SharedWithSimulator();
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  operation fault suite crashed: " + ex);
            return 1;
        }
        finally
        {
            _steps.BeforeFinishStep = null;
            NetSession.StopOutbox();
            NetSession.PeerSenders.TryRemove(PeerKey, out _);
            NetSession.PeerSenders.TryRemove(BrokenPeer, out _);
            NetSession.PeerSenders.TryRemove(SecondPeer, out _);
            if (savedSender != null) NetSession.PeerSenders[PeerKey] = savedSender;
            ModEntry.Net = savedNet;
            instanceField.SetValue(null, savedInstance);
            lastRetryField.SetValue(null, savedLastRetry);
            running.SetValue(null, savedRunning);
            journalPath.SetValue(null, savedPath);
            committed.Clear();
            foreach (object entry in savedCommitted) committed.Add(entry);
            HostDeferredCommands.Queue.Clear();
            HostDeferredCommands.Queue.AddRange(savedQueue);
            SharedState.Set("VTMP.IsHost", savedHost);
            SharedState.Set("VTMP.IsActive", savedActive);
            MultiplayerState.WorldInstanceId = savedWorld;
            MultiplayerState.JoinReplay = savedJoinReplay;
            ModEntry.ReplayingJournal = savedReplaying;
            SessionController.Transition(savedRole, savedState, "operation-fault-test-restore");
            HostPeerRegistry.Clear();
            OperationStreams.OnWorldStarted();
            MutationJournal.Reset();
            MpOpContext.EndOp();
        }
    }

    private static void RunCase(ModEntry instance, bool deferred, string fault, IList committed)
    {
        string label = $"FAULT [{(deferred ? "deferred" : "direct")}, {fault}]: ";
        OperationStreams.OnWorldStarted();
        HostPeerRegistry.Clear();
        HostPeerRegistry.Open(PeerKey, "FaultTest", Nonce);
        HostPeerRegistry.SetPhase(PeerKey, HostPeerPhase.Ready);
        HostPeerRegistry.MarkReady(PeerKey, out _);
        OperationStreams.RegisterPeer(PeerKey, Nonce);
        while (Sent.TryDequeue(out _)) { }

        var steps = new List<string>();
        _steps.BeforeFinishStep = step =>
        {
            steps.Add(step);
            // уборка старых записей внутри Complete спотыкается о пустую запись, когда исход уже записан
            if (step == "complete" && fault == "complete_inside") Ops()[Seq + 1] = null;
            if (step == fault || fault == "publish_twice" && step.StartsWith("publish")) throw new InvalidOperationException("fault injection: " + step);
        };
        bool threw = false;
        try
        {
            if (deferred) RunDeferred(instance, fault);
            else RunDirect(fault);
        }
        catch (Exception ex)
        {
            threw = true;
            Console.WriteLine("  " + ex);
        }
        _steps.BeforeFinishStep = null;
        Ops().Remove(Seq + 1);

        bool applied = fault is not ("handler" or "complete");
        Check(label + "nothing escapes to the game", !threw);
        Check(label + "the world is rolled back only for a rejected command",
            MutationJournal.Outcome == (applied ? RollbackOutcome.Failed : RollbackOutcome.Full));
        Check(label + "the journal of changes is closed", !MutationJournal.Usable);
        Check(label + "a failed step does not stop the next ones",
            !applied || steps.Where(step => !step.EndsWith("_done") && step != "publish_again").SequenceEqual(new[] { "complete", "journal", "publish" }));
        Check(label + "crash replay never holds a cancelled command or a gap", committed.Count == (applied && !fault.StartsWith("journal") ? 1 : 0));
        Check(label + "world number moves only for an applied command", OperationStreams.WorldSeq == (applied ? 1 : 0));
        Check(label + "nothing is left waiting", HostDeferredCommands.Queue.Count == 0 && OperationStreams.PendingCommandCount() == 0);

        int expected = applied ? NetSession.OpResultCodes.Ok : NetSession.OpResultCodes.Rejected;
        var first = WaitForAck();
        Check(label + "the guest gets one answer that matches the world",
            first.Count(m => m.Type == MsgType.OperationResult) == 1 && AckOf(first)?.ResultCode == expected);
        Check(label + "the guest sees the change only if it stayed",
            first.Any(m => m.Type == MsgType.RenameIntent) == (applied && fault != "publish_twice"));
        Check(label + "the host remembers that guests missed the change", CommandPipeline.TakePublishLost() == (fault is "publish_twice" or "bad_frame"));

        // та же команда ещё раз: выполнять нельзя, ответ обязан быть прежним
        bool ranAgain = Begin(Message());
        var again = WaitForAck();
        Check(label + "the same command again is not run and gets the same answer", !ranAgain && AckOf(again)?.ResultCode == expected);
        if (ranAgain)
        {
            NetSession.EndOpBuffer(flush: false, 0);
        }
        MutationJournal.Close();
        MpOpContext.EndOp();
    }

    // Запись симулятора (simtest) через настоящий конвейер: ответы и мир обязаны быть теми же, что в модели
    private static void SharedWithSimulator()
    {
        string path = Path.Combine(RepositoryRoot(), "simtest", "Fixtures", "shared-commands");
        var inputs = File.ReadAllLines(path + ".jsonl").Skip(1).Select(JObject.Parse).ToList();
        OperationStreams.OnWorldStarted();
        HostPeerRegistry.Clear();
        NetSession.PeerSenders[SecondPeer] = NetSession.PeerSenders[PeerKey];
        var peers = new Dictionary<string, int> { ["A"] = PeerKey, ["B"] = SecondPeer };
        foreach (var peer in peers)
        {
            HostPeerRegistry.Open(peer.Value, peer.Key, "session-" + peer.Key);
            HostPeerRegistry.SetPhase(peer.Value, HostPeerPhase.Ready);
            HostPeerRegistry.MarkReady(peer.Value, out _);
            OperationStreams.RegisterPeer(peer.Value, "session-" + peer.Key);
        }
        var world = new SortedDictionary<string, long>(StringComparer.Ordinal);
        var sent = new Dictionary<(string, long), string>();
        var seen = new List<string>();
        foreach (var input in inputs)
        {
            string guest = (string)input["guest"];
            long opSeq = (long?)input["opSeq"] ?? 0, amount = (long?)input["amount"] ?? 0;
            switch ((string)input["event"])
            {
                case "company": world["company:1:money"] = amount; continue;
                case "connect" or "drop": continue;
            }
            string json = (string)input["event"] == "repeat" ? sent[(guest, opSeq)] : $"{input["op"]}:{amount}:{input["cell"]}";
            sent.TryAdd((guest, opSeq), json);
            while (Sent.TryDequeue(out _)) { }
            var message = new NetMessage { Type = MsgType.BuildIntent, JoinNonce = "session-" + guest, OpSeq = opSeq };
            var begin = typeof(ModEntry).GetMethod("BeginHostOperation", Any);
            if ((bool)begin.Invoke(null, new object[] { message, peers[guest], json }))
            {
                MutationJournal.NoteInvertibleTestProbe();
                string[] parts = json.Split(':');
                long money = world["company:1:money"];
                if (parts[0] == "spend" && money < amount) MpOpContext.Reject("no_money");
                else if (parts[0] == "cell") world["cell:" + parts[2]] = amount;
                else world["company:1:money"] = money + (parts[0] == "earn" ? amount : -amount);
                typeof(ModEntry).GetMethod("CompleteHostOperation", Any).Invoke(null, new object[] { message, peers[guest], json, true });
            }
            var ack = AckOf(WaitForAck());
            string result = ack?.ResultCode switch
            {
                NetSession.OpResultCodes.Ok => "ok",
                NetSession.OpResultCodes.Rejected => "rejected",
                NetSession.OpResultCodes.ContentMismatch => "ContentMismatch",
                _ => "code " + ack?.ResultCode
            };
            seen.Add($"{guest} {ack?.OpSeq} {result} {ack?.WorldSeq}");
        }
        seen.AddRange(world.Select(pair => $"{pair.Key}={pair.Value}"));
        string[] expected = File.ReadAllLines(path + ".answers.txt");
        Check($"SIMTEST: the real pipeline answers like the simulator ({string.Join("; ", seen)})", seen.SequenceEqual(expected));
    }

    private static string RepositoryRoot()
    {
        string directory = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(directory, "version.json"))) directory = Path.GetDirectoryName(directory);
        return directory;
    }

    private static NetMessage Message() => new() { Type = MsgType.BuildIntent, JoinNonce = Nonce, OpSeq = Seq };

    private static bool Begin(NetMessage message)
    {
        return (bool)typeof(ModEntry).GetMethod("BeginHostOperation", Any).Invoke(null, new object[] { message, PeerKey, Json });
    }

    // то, что сделал бы обработчик: изменение мира и сообщение о нём гостям
    private static void Apply(string fault)
    {
        MutationJournal.NoteInvertibleTestProbe();
        if (fault == "bad_frame") Buffer().Add(null);
        if (fault == "bad_peer") AddBrokenPeerFrame();
        NetSession.SendToPeerKey(PeerKey, MpJson.Serialize(new NetMessage { Type = MsgType.RenameIntent }));
        if (fault == "handler") throw new InvalidOperationException("fault injection: handler");
    }

    private static void RunDirect(string fault)
    {
        var message = Message();
        Check("FAULT [direct, " + fault + "]: command begins", Begin(message));
        bool handled = true;
        try { Apply(fault); }
        catch (InvalidOperationException) { handled = false; }
        typeof(ModEntry).GetMethod("CompleteHostOperation", Any).Invoke(null, new object[] { message, PeerKey, Json, handled });
    }

    private static void RunDeferred(ModEntry instance, string fault)
    {
        string hash = OperationStreams.HashOf(Json);
        OperationStreams.Begin(PeerKey, Nonce, Seq, hash, out _);
        OperationStreams.Defer(PeerKey, Nonce, Seq);
        HostDeferredCommands.Queue.Add(new DeferredCommand { Json = Json, Msg = Message(), PeerKey = PeerKey, Hash = hash, QueuedAt = Now, Bytes = 1 });
        typeof(ModEntry).GetMethod("EnsureMsgHandlers", Any).Invoke(instance, null);
        var handlersField = typeof(ModEntry).GetField("_msgHandlers", Any);
        var handlers = (Dictionary<MsgType, Action<NetMessage, int>>)handlersField.GetValue(instance);
        var original = handlers[MsgType.BuildIntent];
        handlers[MsgType.BuildIntent] = (_, _) => Apply(fault);
        try { instance.RetryDeferredCommands(Now, HostDeferredCommands.RetryCore); }
        finally { handlers[MsgType.BuildIntent] = original; }
    }

    private static IDictionary Ops()
    {
        var streams = (IDictionary)typeof(OperationStreams).GetField("_byNonce", Any).GetValue(null);
        return (IDictionary)streams[Nonce].GetType().GetField("Ops", Any).GetValue(streams[Nonce]);
    }

    private static IList Buffer() => (IList)typeof(NetSession).GetField("_opBuffer", Any).GetValue(null);

    // сообщение игроку, у которого только что оборвалась связь
    private static void AddBrokenPeerFrame()
    {
        var buffer = Buffer();
        object frame = Activator.CreateInstance(buffer.GetType().GetGenericArguments()[0], true);
        frame.GetType().GetField("Kind", Any).SetValue(frame, (byte)1);
        frame.GetType().GetField("Payload", Any).SetValue(frame, Encoding.UTF8.GetBytes("{}"));
        frame.GetType().GetField("Recipients", Any).SetValue(frame, new[] { BrokenPeer });
        buffer.Add(frame);
    }

    private static NetMessage AckOf(NetMessage[] messages) => messages.FirstOrDefault(m => m.Type == MsgType.OperationResult);

    private static NetMessage[] WaitForAck()
    {
        var received = new List<NetMessage>();
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!received.Any(m => m.Type == MsgType.OperationResult) && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
            while (Sent.TryDequeue(out var message)) received.Add(message);
        }
        // второй ответ, если он есть, приходит следом
        Thread.Sleep(60);
        while (Sent.TryDequeue(out var message)) received.Add(message);
        return received.ToArray();
    }
}
