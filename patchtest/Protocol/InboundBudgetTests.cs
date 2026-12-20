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
}
