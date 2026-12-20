using System;
using System.Text;
using Newtonsoft.Json;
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
}
