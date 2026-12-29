using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// T-16: общие ворота должны действовать не только на первом входе, но и на
// deferred-повторе: payload-кап и чужой WorldInstanceId не доходят до Handle,
// операция закрывается терминально и получает ровно один Rejected ack.
internal static class DeferredGateTests
{
    private const int PeerKey = 88021;
    private const string Nonce = "deferred-gate-test";

    private static int _failed;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- Deferred shared gate --");
        FieldInfo listField = typeof(ModEntry).GetField("_deferredCommands",
            BindingFlags.NonPublic | BindingFlags.Static);
        FieldInfo lastRetryField = typeof(ModEntry).GetField("_lastDeferredCommandRetry",
            BindingFlags.NonPublic | BindingFlags.Static);
        Check("GATE: deferred queue/lastRetry fields found", listField != null && lastRetryField != null);
        if (listField == null || lastRetryField == null)
        {
            return 1;
        }
        var list = (IList)listField.GetValue(null);
        var savedQueue = new ArrayList();
        foreach (object item in list) savedQueue.Add(item);
        float savedLastRetry = (float)lastRetryField.GetValue(null);
        NetSession savedNet = ModEntry.Net;
        string savedWorld = MultiplayerState.WorldInstanceId;
        bool savedJoinReplay = MultiplayerState.JoinReplay;
        bool savedHost = SharedState.Get<bool>("VTMP.IsHost");
        bool savedActive = SharedState.Get<bool>("VTMP.IsActive");
        SessionRole savedRole = SessionController.Role;
        SessionState savedState = SessionController.State;
        var acks = new ConcurrentQueue<string>();
        NetSession.PeerSenders.TryRemove(PeerKey, out var savedSender);
        try
        {
            list.Clear();
            NetSession.StopOutbox();
            NetSession.PeerSenders[PeerKey] = (key, payload) =>
                acks.Enqueue(Encoding.UTF8.GetString(payload));
            ModEntry.Net = new NetSession();
            SharedState.Set("VTMP.IsHost", true);
            SharedState.Set("VTMP.IsActive", true);
            MultiplayerState.JoinReplay = false;
            MpOpContext.EndOp();
            OperationStreams.OnWorldStarted();
            HostPeerRegistry.Clear();
            SessionController.Transition(SessionRole.Host, SessionState.Hosting, "deferred-gate-test");

            Check("GATE: context policy requires Hosting/Ready",
                ModEntry.ShouldRetryDeferredInContext(true, HostPeerPhase.Ready)
                && !ModEntry.ShouldRetryDeferredInContext(false, HostPeerPhase.Ready)
                && !ModEntry.ShouldRetryDeferredInContext(true, HostPeerPhase.WaitingReady)
                && !ModEntry.ShouldRetryDeferredInContext(true, HostPeerPhase.Transferring)
                && !ModEntry.ShouldRetryDeferredInContext(true, null));

            RunCase(list, lastRetryField, acks, "payload over cap", PeerKey, Nonce,
                new NetMessage
                {
                    Type = MsgType.BuildIntent,
                    WorldInstanceId = "gate-world-current",
                    Obstacles = new BuildingRefDto[257]
                }, HostPeerPhase.Ready);
            RunCase(list, lastRetryField, acks, "foreign WorldInstanceId", PeerKey, Nonce,
                new NetMessage
                {
                    Type = MsgType.BuildIntent,
                    WorldInstanceId = "gate-world-other"
                }, HostPeerPhase.Ready);
            RunCase(list, lastRetryField, acks, "rail refs over cap", PeerKey, Nonce,
                new NetMessage
                {
                    Type = MsgType.RailElectrificationIntent,
                    RailRefs = new BuildingRefDto[CommandPayloadLimits.MaxRailRefsPerIntent + 1]
                }, HostPeerPhase.Ready);
            RunCase(list, lastRetryField, acks, "track arrays over sum", PeerKey, Nonce,
                new NetMessage
                {
                    Type = MsgType.TrackBuildConfirmed,
                    TrackSegments = new TrackSegmentDto[CommandPayloadLimits.MaxTrackPayloadArraySum + 1]
                }, HostPeerPhase.Ready);
            RunCase(list, lastRetryField, acks, "peer not Ready (WaitingReady)", PeerKey, Nonce,
                new NetMessage
                {
                    Type = MsgType.BuildIntent,
                    WorldInstanceId = "gate-world-current"
                }, HostPeerPhase.WaitingReady);
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  deferred gate suite crashed: " + ex);
            return 1;
        }
        finally
        {
            NetSession.StopOutbox();
            NetSession.PeerSenders.TryRemove(PeerKey, out _);
            if (savedSender != null) NetSession.PeerSenders[PeerKey] = savedSender;
            ModEntry.Net = savedNet;
            SharedState.Set("VTMP.IsHost", savedHost);
            SharedState.Set("VTMP.IsActive", savedActive);
            MultiplayerState.WorldInstanceId = savedWorld;
            MultiplayerState.JoinReplay = savedJoinReplay;
            SessionController.Transition(savedRole, savedState, "deferred-gate-test-restore");
            HostPeerRegistry.Clear();
            OperationStreams.OnWorldStarted();
            MpOpContext.EndOp();
            lastRetryField.SetValue(null, savedLastRetry);
            list.Clear();
            foreach (object item in savedQueue) list.Add(item);
        }
    }

    private static void RunCase(IList list, FieldInfo lastRetryField, ConcurrentQueue<string> acks,
        string label, int peerKey, string nonce, NetMessage msg, HostPeerPhase phase)
    {
        const float now = 100f;
        const long seq = 77;
        while (acks.TryDequeue(out _)) { }
        OperationStreams.OnWorldStarted();
        HostPeerRegistry.Clear();
        MultiplayerState.WorldInstanceId = "gate-world-current";
        HostPeerRegistry.Open(peerKey, "GateTest", nonce);
        HostPeerRegistry.SetPhase(peerKey, phase);
        if (phase == HostPeerPhase.Ready)
        {
            HostPeerRegistry.MarkReady(peerKey, out _);
        }
        OperationStreams.RegisterPeer(peerKey, nonce);
        string json = "{\"gate\":" + label.GetHashCode() + "}";
        string hash = OperationStreams.HashOf(json);
        Check("GATE [" + label + "]: test stream begins",
            OperationStreams.Begin(peerKey, nonce, seq, hash, out _) == OperationStreams.Verdict.Proceed);
        OperationStreams.Defer(peerKey, nonce, seq);
        msg.JoinNonce = nonce;
        msg.OpSeq = seq;
        var cmd = new ModEntry.DeferredCommand
        {
            Json = json,
            Msg = msg,
            PeerKey = peerKey,
            Hash = hash,
            QueuedAt = now,
            Bytes = 1
        };
        list.Add(cmd);
        lastRetryField.SetValue(null, 0f);
        bool coreCalled = false;
        var instance = (ModEntry)RuntimeHelpers.GetUninitializedObject(typeof(ModEntry));
        instance.RetryDeferredCommands(now, _ => coreCalled = true);
        Check("GATE [" + label + "]: retry core/Handle was not entered", !coreCalled);
        Check("GATE [" + label + "]: queue entry removed", list.Count == 0);
        Check("GATE [" + label + "]: operation is terminal rejected",
            OperationStreams.Begin(peerKey, nonce, seq, hash, out _) == OperationStreams.Verdict.DuplicateRejected);
        Check("GATE [" + label + "]: MpOpContext was never opened", MpOpContext.CurrentOpSeq == 0);

        DateTime deadline = DateTime.UtcNow.AddSeconds(3);
        while (acks.Count == 0 && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
        }
        Thread.Sleep(120);
        var received = acks.ToArray();
        Check("GATE [" + label + "]: exactly one terminal ack", received.Length == 1);
        bool ackOk = received.Length == 1;
        if (ackOk)
        {
            var ack = JsonConvert.DeserializeObject<NetMessage>(received[0]);
            ackOk = ack != null
                && ack.Type == MsgType.OperationResult
                && ack.OpSeq == seq
                && ack.JoinNonce == nonce
                && ack.ResultCode == NetSession.OpResultCodes.Rejected;
        }
        Check("GATE [" + label + "]: ack is OperationResult/Rejected", ackOk);
    }
}
