using System;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Регрессия P0: входящий трафик не должен быть неограниченным по памяти,
// размеру/глубине JSON и числу кадров от одного пира.
internal static class InboundBudgetTests
{
    private const int Peer = 70101;
    private const int Peer2 = 70102;
    private const int Peer3 = 70103;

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
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- InboundBudget / JSON bounds --");
        Cleanup();
        try
        {
            CheckInboxMessageBudget();
            CheckInboxByteBudget();
            CheckRateBucket();
            CheckJsonDepthAndCompressionBounds();
            CheckDeliverFramePath();
            CheckTcpGuestFrameCap();
            CheckJoinGateByteBudget();
            CheckStableInboundIdentity();
            CheckPendingTcpLimit();
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  inbound budget suite crashed: " + ex);
            return 1;
        }
        finally
        {
            Cleanup();
        }
    }

    private static void CheckInboxMessageBudget()
    {
        Cleanup();
        bool allAccepted = true;
        for (int i = 0; i < NetSession.InboxPeerMaxMessages; i++)
        {
            if (!NetSession.TryEnqueueInbox(1, Peer, "{}"))
            {
                allAccepted = false;
                break;
            }
        }
        Check("INBOX: per-peer message limit accepts exactly capacity", allAccepted);
        Check("INBOX: next message of same peer rejected",
            !NetSession.TryEnqueueInbox(1, Peer, "{}"));
        Check("INBOX: another peer keeps its own budget",
            NetSession.TryEnqueueInbox(1, Peer2, "{}"));
        Check("INBOX: dequeue releases budget",
            NetSession.TryDequeueInbox(out string raw) && raw.EndsWith("|70101|{}", StringComparison.Ordinal));
        Check("INBOX: after release same peer accepted again",
            NetSession.TryEnqueueInbox(1, Peer, "{}"));
        Cleanup();
    }

    private static void CheckInboxByteBudget()
    {
        Cleanup();
        int chars = (int)(NetSession.InboxPeerMaxBytes / 2) + 1;
        string tooBig = new string('x', chars);
        Check("INBOX: oversized peer string rejected before enqueue",
            !NetSession.TryEnqueueInbox(1, Peer, tooBig));
        Check("INBOX: oversized rejection did not consume other peer's budget",
            NetSession.TryEnqueueInbox(1, Peer2, "{}"));
        Cleanup();
    }

    private static void CheckRateBucket()
    {
        Cleanup();
        int burst = (int)NetSession.InboundBurstMessages;
        bool all = true;
        for (int i = 0; i < burst; i++)
        {
            if (!NetSession.TryConsumeInboundFrame(Peer, 1))
            {
                all = false;
                break;
            }
        }
        Check("RATE: message burst accepted", all);
        Check("RATE: next message over burst rejected",
            !NetSession.TryConsumeInboundFrame(Peer, 1));
        Check("RATE: other peer has independent bucket",
            NetSession.TryConsumeInboundFrame(Peer2, 1));
        Check("RATE: host/broadcast peer key 0 is exempt",
            NetSession.TryConsumeInboundFrame(0, long.MaxValue));

        NetSession.ResetInboundBudgets();
        Check("RATE: bytes above burst rejected",
            !NetSession.TryConsumeInboundFrame(Peer, (long)NetSession.InboundBurstBytes + 1));
        Check("RATE: rejected oversized frame still charges tokens",
            !NetSession.TryConsumeInboundFrame(Peer, 1024 * 1024));
        NetSession.ResetInboundBudgets();
        Check("RATE: exact byte burst accepted",
            NetSession.TryConsumeInboundFrame(Peer, (long)NetSession.InboundBurstBytes));
        Check("RATE: next oversized request rejected after burst",
            !NetSession.TryConsumeInboundFrame(Peer, (long)NetSession.InboundBurstBytes + 1));
        Cleanup();
    }

    private static void CheckJsonDepthAndCompressionBounds()
    {
        int depth = NetSession.InboundJsonMaxDepth + 4;
        string deep = new string('[', depth) + new string(']', depth);
        bool threw = false;
        try
        {
            MpJson.Deserialize<object>(deep);
        }
        catch (JsonException)
        {
            threw = true;
        }
        Check("JSON: nesting beyond MaxDepth rejected during deserialize", threw);

        string flat = "{\"Type\":1}";
        Check("JSON: small flat message still accepted",
            MpJson.Deserialize<NetMessage>(flat) != null);

        byte[] raw = Encoding.UTF8.GetBytes(new string('x', 200_000));
        bool compressed = FrameCompression.TryCompress(raw, out byte[] packed);
        Check("JSON: compression test frame produced", compressed);
        if (compressed)
        {
            Check("JSON: decompressed size above supplied cap rejected",
                !FrameCompression.TryDecompress(packed, 1024, out _));
            Check("JSON: within supplied cap still inflates",
                FrameCompression.TryDecompress(packed, raw.Length, out byte[] inflated)
                && inflated.Length == raw.Length);
        }
    }

    private static void CheckDeliverFramePath()
    {
        Cleanup();
        bool priorHost = SharedState.Get<bool>("VTMP.IsHost");
        SharedState.Set("VTMP.IsHost", true);
        try
        {
            NetSession session = new NetSession();
            byte[] huge = new byte[NetSession.InboundGuestFrameMaxBytes + 1];
            session.DeliverFrame(Peer, 1, NetSession.FrameKindJson, huge);
            session.DeliverFrame(Peer, 1, NetSession.FrameKindJson, new byte[1024 * 1024]);
            Check("DELIVER: oversized guest frame charges budget (no free bypass)",
                !NetSession.TryDequeueInbox(out _));

            Cleanup();
            string json = MpJson.Serialize(new NetMessage
            {
                Type = MsgType.Ping,
                Reason = new string('x', 4096)
            });
            byte[] raw = Encoding.UTF8.GetBytes(json);
            bool compressed = FrameCompression.TryCompress(raw, out byte[] packed);
            Check("DELIVER: compressed test frame produced", compressed);
            if (compressed)
            {
                session.DeliverFrame(Peer, 1, 8, packed);
                session.DeliverFrame(Peer, 1, 8, packed);
                int got = 0;
                while (NetSession.TryDequeueInbox(out string rawJson))
                {
                    NetSession.ParseGenerationAndPeerTag(ref rawJson, out _);
                    NetMessage msg = MpJson.Deserialize<NetMessage>(rawJson);
                    if (msg != null && msg.Type == MsgType.Ping)
                    {
                        got++;
                    }
                }
                Check("DELIVER: two compressed frames back-to-back accepted", got == 2);
            }
        }
        finally
        {
            Cleanup();
            SharedState.Set("VTMP.IsHost", priorHost);
        }
    }

    private static void CheckTcpGuestFrameCap()
    {
        TcpListener listener = null;
        TcpClient client = null;
        TcpClient accepted = null;
        TcpPeerConnection connection = null;
        try
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            client = new TcpClient();
            client.Connect(IPAddress.Loopback, port);
            accepted = listener.AcceptTcpClient();
            using var closed = new ManualResetEventSlim(false);
            connection = new TcpPeerConnection(accepted, Peer, (kind, payload) => { }, () => closed.Set(), "budget-test");
            connection.Start();

            int payloadLength = NetSession.InboundGuestFrameMaxBytes + 1;
            int frameLength = payloadLength + 1;
            byte[] header =
            {
                (byte)(frameLength >> 24),
                (byte)(frameLength >> 16),
                (byte)(frameLength >> 8),
                (byte)frameLength,
                NetSession.FrameKindJson
            };
            client.GetStream().Write(header, 0, header.Length);
            Check("TCP: oversized guest frame closes before allocation/payload read", closed.Wait(3000));
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  TCP guest frame cap crashed: " + ex);
            _failed++;
        }
        finally
        {
            connection?.Close();
            client?.Close();
            accepted?.Close();
            listener?.Stop();
        }
    }

    private static void CheckJoinGateByteBudget()
    {
        MethodInfo add = typeof(ModEntry).GetMethod("BufferJoinGateCommand",
            BindingFlags.NonPublic | BindingFlags.Static);
        FieldInfo field = typeof(ModEntry).GetField("_joinGateBuffer",
            BindingFlags.NonPublic | BindingFlags.Static);
        var buffers = (System.Collections.IDictionary)field?.GetValue(null);
        Check("JOIN-GATE: byte-budget test hooks found", add != null && buffers != null);
        if (add == null || buffers == null)
        {
            return;
        }
        buffers.Clear();
        try
        {
            string big = new string('x', 1024 * 1024);
            int accepted = 0;
            for (int i = 0; i < 6; i++)
            {
                if ((bool)add.Invoke(null, new object[] { Peer, big }))
                {
                    accepted++;
                }
            }
            Check("JOIN-GATE: per-peer byte budget stops six 1M-char commands", accepted > 0 && accepted < 6);
        }
        finally
        {
            buffers.Clear();
        }
    }

    private static void ExhaustInboundMessages(int peerKey)
    {
        int burst = (int)NetSession.InboundBurstMessages;
        for (int i = 0; i < burst; i++)
        {
            NetSession.TryConsumeInboundFrame(peerKey, 1);
        }
    }

    private static void CheckStableInboundIdentity()
    {
        Cleanup();
        var savedDescs = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<int, string>>(NetSession.PeerDescs);
        var savedSteam = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<int, ulong>>(NetSession.PeerSteamIds);
        try
        {
            NetSession.PeerDescs.Clear();
            NetSession.PeerSteamIds.Clear();
            NetSession.PeerDescs[Peer] = "tcp-peer:198.51.100.7:40000";
            ExhaustInboundMessages(Peer);
            Check("BUCKET: exhausted peer rejected", !NetSession.TryConsumeInboundFrame(Peer, 1));
            NetSession.PeerDescs.Clear();
            NetSession.PeerDescs[Peer2] = "tcp-peer:198.51.100.7:40001";
            Check("BUCKET: reconnect from same IP reuses exhausted bucket",
                !NetSession.TryConsumeInboundFrame(Peer2, 1));

            Cleanup();
            NetSession.PeerDescs.Clear();
            NetSession.PeerDescs[Peer] = "tcp-peer:[::ffff:198.51.100.8]:40000";
            ExhaustInboundMessages(Peer);
            NetSession.PeerDescs.Clear();
            NetSession.PeerDescs[Peer2] = "tcp-peer:198.51.100.8:40001";
            Check("BUCKET: IPv4-mapped and IPv4 addresses share identity",
                !NetSession.TryConsumeInboundFrame(Peer2, 1));

            Cleanup();
            NetSession.PeerDescs.Clear();
            const ulong steamId = 76561198000000001UL;
            NetSession.PeerSteamIds[Peer] = steamId;
            ExhaustInboundMessages(Peer);
            NetSession.PeerSteamIds.Clear();
            NetSession.PeerSteamIds[Peer2] = steamId;
            Check("BUCKET: reconnect with same SteamId reuses exhausted bucket",
                !NetSession.TryConsumeInboundFrame(Peer2, 1));

            Cleanup();
            NetSession.PeerSteamIds.Clear();
            NetSession.PeerSteamIds[Peer3] = 76561198000000002UL;
            ExhaustInboundMessages(Peer3);
            Check("BUCKET: exhausted before idle TTL", !NetSession.TryConsumeInboundFrame(Peer3, 1));
            NetSession.SweepInboundBucketsAt(1.0e12);
            Check("BUCKET: idle TTL sweep removes old bucket",
                NetSession.TryConsumeInboundFrame(Peer3, 1));
        }
        finally
        {
            Cleanup();
            NetSession.PeerDescs.Clear();
            foreach (var pair in savedDescs)
            {
                NetSession.PeerDescs[pair.Key] = pair.Value;
            }
            NetSession.PeerSteamIds.Clear();
            foreach (var pair in savedSteam)
            {
                NetSession.PeerSteamIds[pair.Key] = pair.Value;
            }
        }
    }

    private static void CheckPendingTcpLimit()
    {
        MethodInfo canAccept = typeof(NetSession).GetMethod("CanAcceptPendingTcpConnection",
            BindingFlags.NonPublic | BindingFlags.Static);
        Check("TCP-LIMIT: pending-connection check found", canAccept != null);
        if (canAccept == null)
        {
            return;
        }
        var saved = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<int, string>>(NetSession.PeerDescs);
        NetSession.PeerDescs.Clear();
        try
        {
            const string ip1 = "203.0.113.10";
            int sameIp = 0;
            for (int i = 0; i < 6; i++)
            {
                if (!(bool)canAccept.Invoke(null, new object[] { ip1 }))
                {
                    break;
                }
                NetSession.PeerDescs[900000 + i] = $"tcp-peer:{ip1}:{40000 + i}";
                sameIp++;
            }
            Check("TCP-LIMIT: one IP cannot hold more than four pending sockets", sameIp == 4);
            int total = sameIp;
            for (int ip = 0; ip < 3; ip++)
            {
                string other = $"203.0.113.{20 + ip}";
                for (int i = 0; i < 4; i++)
                {
                    if ((bool)canAccept.Invoke(null, new object[] { other }))
                    {
                        NetSession.PeerDescs[910000 + ip * 10 + i] = $"tcp-peer:{other}:{40000 + i}";
                        total++;
                    }
                }
            }
            Check("TCP-LIMIT: global pending cap reached at sixteen", total == 16);
            Check("TCP-LIMIT: new IP rejected after global cap",
                !(bool)canAccept.Invoke(null, new object[] { "203.0.113.99" }));
        }
        finally
        {
            NetSession.PeerDescs.Clear();
            foreach (var pair in saved)
            {
                NetSession.PeerDescs[pair.Key] = pair.Value;
            }
        }
    }
}
