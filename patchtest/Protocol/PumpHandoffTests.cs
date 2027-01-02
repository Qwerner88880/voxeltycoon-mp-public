using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// T-14: детерминированный стресс handoff Inbox → ParkedHead → main.
internal static class PumpHandoffTests
{
    private const int Peer = 91101;
    private static int _failed;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    private static void Cleanup()
    {
        while (NetSession.TryDequeueInbox(out _)) { }
        while (NetSession.TryDequeueParkedHead(out _)) { }
        NetSession.ResetInboundBudgets();
        HostPeerRegistry.Clear();
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- T-14 Pump handoff / parking overflow --");
        Cleanup();
        try
        {
            CheckOrderAndNoLoss();
            CheckHandoffOverflowCounter();
            CheckPumpOverflowCounter();
            CheckBinaryAndJsonQueuesIndependent();
            CheckReplayOverflowVisible();
            CheckRefusalEndsTheJoin();
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  pump handoff suite crashed: " + ex);
            return 1;
        }
        finally
        {
            Cleanup();
        }
    }

    private static SaveSync NewPump()
    {
        return new SaveSync(new NetSession());
    }

    private static void Invoke(object target, string method, params object[] args)
    {
        MethodInfo mi = target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic);
        if (mi == null) throw new MissingMethodException(target.GetType().Name, method);
        mi.Invoke(target, args);
    }

    private static bool PumpMessage(SaveSync sync, string raw)
    {
        MethodInfo mi = typeof(SaveSync).GetMethod("PumpMessage", BindingFlags.Instance | BindingFlags.NonPublic);
        if (mi == null) throw new MissingMethodException(nameof(SaveSync), "PumpMessage");
        return (bool)mi.Invoke(sync, new object[] { raw });
    }

    private static List<string> ParkedList(SaveSync sync)
    {
        FieldInfo fi = typeof(SaveSync).GetField("_parked", BindingFlags.Instance | BindingFlags.NonPublic);
        return (List<string>)fi.GetValue(sync);
    }

    private static string Frame(int i)
    {
        return NetSession.CurrentGeneration + "|" + Peer + "|"
            + MpJson.Serialize(new NetMessage { Type = MsgType.Chat, ChatText = "handoff-" + i });
    }

    // Отказ хоста заканчивает вход сразу: остановка сети помечает попытку отменённой, и больше убрать за ней некому
    private static void CheckRefusalEndsTheJoin()
    {
        var (role, state, active, host) = (SessionController.Role, SessionController.State, SharedState.Raw("VTMP.IsActive"), SharedState.Raw("VTMP.IsHost"));
        try
        {
            // текст отказа берётся у Unity, поэтому здесь сама уборка; весь путь проходит сценарий version_refused
            SharedState.Set("VTMP.IsHost", false);
            foreach (var joining in new[] { SessionState.Connecting, SessionState.ReceivingCheckpoint })
            {
                SessionController.Transition(SessionRole.Client, joining, "refusal-test");
                Invoke(NewPump(), "EndRefusedJoin");
                Check($"refused join: {joining} ends with the guest out of the session",
                    SessionController.Role == SessionRole.Off && SessionController.State == SessionState.Solo);
            }
            SessionController.Transition(SessionRole.Client, SessionState.Reconnecting, "refusal-test");
            Invoke(NewPump(), "EndRefusedJoin");
            Check("refused join: an open world is left to the reconnect driver", SessionController.State == SessionState.Reconnecting);
        }
        finally
        {
            SessionController.Transition(role, state, "refusal-test-restore");
            SharedState.Set("VTMP.IsActive", active);
            SharedState.Set("VTMP.IsHost", host);
        }
    }

    private static void CheckOrderAndNoLoss()
    {
        Cleanup();
        NetSession net = new NetSession();
        SaveSync sync = new SaveSync(net);
        var expected = new List<string>();
        for (int i = 0; i < 5; i++)
        {
            string frame = Frame(i);
            Check("T-14: enqueue old " + i, NetSession.TryEnqueueInbox(NetSession.CurrentGeneration, Peer, frame.Substring(frame.IndexOf('|', frame.IndexOf('|') + 1) + 1)));
            NetSession.TryDequeueInbox(out string raw);
            expected.Add(raw);
            PumpMessage(sync, raw);
        }
        for (int i = 5; i < 8; i++)
        {
            string frame = Frame(i);
            string json = frame.Substring(frame.IndexOf('|', frame.IndexOf('|') + 1) + 1);
            NetSession.TryEnqueueInbox(NetSession.CurrentGeneration, Peer, json);
            expected.Add(frame);
        }
        Invoke(sync, "HandInboxToMainThread");
        Check("T-14: handoff drains Inbox and publishes ParkedHead",
            NetSession.ParkedHead.Count == 8 && net.Inbox.Count == 0);
        Check("T-14: PumpOwnsInbox false after handoff", !sync.PumpOwnsInbox);
        var actual = new List<string>();
        while (NetSession.TryDequeueParkedHead(out string raw)) actual.Add(raw);
        bool same = actual.Count == expected.Count;
        for (int i = 0; same && i < expected.Count; i++) same = actual[i] == expected[i];
        Check("T-14: ParkedHead preserves exact Inbox order without duplicates/loss", same);
        Check("T-14: handoff metric counts all 8 messages", NetSession.ParkHandoffCount == 8);
    }

    private static void CheckHandoffOverflowCounter()
    {
        Cleanup();
        NetSession net = new NetSession();
        SaveSync sync = new SaveSync(net);
        List<string> parked = ParkedList(sync);
        for (int i = 0; i < 9999; i++) parked.Add("dummy-" + i);
        NetSession.TryEnqueueInbox(NetSession.CurrentGeneration, Peer, "{}");
        Invoke(sync, "HandInboxToMainThread");
        Check("T-14: exactly 10000 handoff is not overflow",
            NetSession.ParkOverflowCount == 0
            && NetSession.ParkedHead.Count == 10000
            && net.Inbox.Count == 0
            && NetSession.ParkHandoffCount == 10000);

        Cleanup();
        net = new NetSession();
        sync = new SaveSync(net);
        parked = ParkedList(sync);
        for (int i = 0; i < 9999; i++) parked.Add("dummy-" + i);
        NetSession.TryEnqueueInbox(NetSession.CurrentGeneration, Peer, "{}");
        NetSession.TryEnqueueInbox(NetSession.CurrentGeneration, Peer, "{}");
        Invoke(sync, "HandInboxToMainThread");
        Check("T-14: handoff with 10001 messages increments overflow metric", NetSession.ParkOverflowCount == 1);
        Check("T-14: handoff overflow leaves remaining Inbox for main thread",
            net.Inbox.Count == 1 && NetSession.ParkedHead.Count == 10000);
        Check("T-14: handoff metric counts 10000 parked", NetSession.ParkHandoffCount == 10000);
    }

    private static void CheckPumpOverflowCounter()
    {
        Cleanup();
        SaveSync sync = NewPump();
        List<string> parked = ParkedList(sync);
        for (int i = 0; i < 10000; i++) parked.Add("dummy-" + i);
        bool pumped = PumpMessage(sync, Frame(9999));
        Check("T-14: PumpMessage rejects new frame when parking is full", !pumped && parked.Count == 10000);
        Check("T-14: PumpMessage overflow is counted, not silent", NetSession.ParkOverflowCount == 1);
    }

    private static void CheckBinaryAndJsonQueuesIndependent()
    {
        Cleanup();
        NetSession net = new NetSession();
        Check("T-14: JSON Inbox enqueue works", NetSession.TryEnqueueInbox(NetSession.CurrentGeneration, Peer, "{}"));
        net.StreamInbox.Enqueue(new byte[] { 1, 2, 3 });
        Check("T-14: binary StreamInbox and JSON Inbox do not consume each other",
            net.StreamInbox.Count == 1 && net.Inbox.Count == 1
            && net.StreamInbox.TryDequeue(out byte[] bytes) && bytes.Length == 3
            && NetSession.TryDequeueInbox(out _));
    }

    private static void CheckReplayOverflowVisible()
    {
        Cleanup();
        const int replayPeer = 91102;
        HostPeerRegistry.Open(replayPeer, "ReplayT14", "replay-t14-nonce");
        HostPeerRegistry.EnqueueReplay(replayPeer, new string('x', 9 * 1024 * 1024));
        var state = HostPeerRegistry.Find(replayPeer);
        Check("T-14: replay overflow flags peer for disconnect and survives in OverflowedPeers",
            state != null && state.ReplayOverflow
            && HostPeerRegistry.OverflowedPeers().Contains(replayPeer));
    }
}
