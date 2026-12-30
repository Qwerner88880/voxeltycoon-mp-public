using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// VT205-07 / VT205-08 + Low VT205-19/20/21/23/26/27/28:
// детерминированные поведенческие тесты outbox-бюджетов (stub-sender), allow-list
// социального релея и дешёвых Low-фиксов. Никакого Unity/Steam runtime не нужно.
internal static class OutboxSecurityTests
{
    private static int _failed;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- OutboxSecurity (VT205-07/08 + Low) --");
        try
        {
            CheckLowLaneByteCap();
            CheckLowLaneItemCap();
            CheckHighLaneOverflowDisconnects();
            CheckSnsRejectedFrameDropsWithoutDisconnect();
            CheckSocialRelaySanitization();
            CheckStrictLiveness();
            CheckLowFixes();
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  outbox security suite crashed: " + ex);
            return 1;
        }
        finally
        {
            try { NetSession.StopOutbox(); } catch { }
            try { NetSession.ResetInboundBudgets(); } catch { }
            try { while (NetSession.TryDequeueInbox(out _)) { } } catch { }
        }
    }

    private static byte[] Frame(int index, int length)
    {
        byte[] payload = new byte[length];
        if (length >= 4)
        {
            BitConverter.GetBytes(index).CopyTo(payload, 0);
        }
        return payload;
    }

    private sealed class GatedSender
    {
        public readonly ConcurrentQueue<int> Delivered = new();
        public readonly ManualResetEventSlim Entered = new(false);
        public readonly ManualResetEventSlim Gate = new(false);
        private int _calls;

        public void Send(byte kind, byte[] payload)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                Entered.Set();
                Gate.Wait(10000);
            }
            Delivered.Enqueue(payload != null && payload.Length >= 4 ? BitConverter.ToInt32(payload, 0) : -1);
        }
    }

    private static long ParseHealth(string health, string field)
    {
        if (health == null) return -1;
        int at = health.IndexOf(field + ":", StringComparison.Ordinal);
        if (at < 0) return -1;
        at += field.Length + 1;
        int end = at;
        while (end < health.Length && char.IsDigit(health[end])) end++;
        return end > at && long.TryParse(health.Substring(at, end - at), out long value) ? value : -1;
    }

    private static bool WaitFor(Func<bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            try { if (condition()) return true; } catch { }
            Thread.Sleep(5);
        }
        return condition();
    }

    // ── VT205-07: Low-очередь (снимки) держит байтовый потолок, теряя САМЫЙ СТАРЫЙ кадр ──
    private static void CheckLowLaneByteCap()
    {
        const int peer = 9201;
        NetSession.StopOutbox();
        var sender = new GatedSender();
        try
        {
            NetSession.RegisterPeerDelegates(peer, new object(), sender.Send, () => { }, null, "outbox-test-low-bytes");
            NetSession.SendReliableWithRetry(peer, 2, Frame(-1, 8), blocking: false, context: "prime");
            bool workerBlocked = sender.Entered.Wait(3000);
            Check("OUTBOX-07: stub sender holds worker (blocked channel)", workerBlocked);

            int flood = (int)(NetSession.OutboxMaxBytesPerPeer / 4096) + 1000;
            for (int i = 0; i < flood; i++)
            {
                NetSession.SendReliableWithRetry(peer, 2, Frame(i, 4096), blocking: false, context: "flood-" + i);
            }
            string health = NetSession.DescribeOutboxHealth();
            long bytes = ParseHealth(health, "bytes");
            long items = ParseHealth(health, "items");
            Check("OUTBOX-07: health reports bounded bytes (" + health + ")",
                bytes > 0 && bytes <= NetSession.OutboxMaxBytesPerPeer);
            Check("OUTBOX-07: low flood kept under item cap", items > 0 && items <= NetSession.OutboxMaxItemsPerPeer);
            Check("OUTBOX-07: slow peer not disconnected by low-lane drops", NetSession.PeerSenders.ContainsKey(peer));

            sender.Gate.Set();
            Check("OUTBOX-07: newest low frame survives (oldest dropped)",
                WaitFor(() => sender.Delivered.Contains(flood - 1), 10000));
            Check("OUTBOX-07: oldest low frame was dropped", !sender.Delivered.Contains(0));
            Check("OUTBOX-07: flood was actually trimmed", sender.Delivered.Count < flood);
        }
        finally
        {
            sender.Gate.Set();
            NetSession.DisconnectPeer(peer, "test cleanup");
            NetSession.StopOutbox();
        }
    }

    // ── VT205-07: item-cap для потока мелких кадров ──
    private static void CheckLowLaneItemCap()
    {
        const int peer = 9204;
        NetSession.StopOutbox();
        var sender = new GatedSender();
        try
        {
            NetSession.RegisterPeerDelegates(peer, new object(), sender.Send, () => { }, null, "outbox-test-low-items");
            NetSession.SendReliableWithRetry(peer, 2, Frame(-1, 8), blocking: false, context: "prime");
            Check("OUTBOX-07: stub sender holds worker (item cap)", sender.Entered.Wait(3000));

            int flood = NetSession.OutboxMaxItemsPerPeer + 1500;
            for (int i = 0; i < flood; i++)
            {
                NetSession.SendReliableWithRetry(peer, 2, Frame(i, 8), blocking: false, context: "tiny-" + i);
            }
            string health = NetSession.DescribeOutboxHealth();
            long bytes = ParseHealth(health, "bytes");
            long items = ParseHealth(health, "items");
            Check("OUTBOX-07: item cap holds for tiny frames (" + health + ")",
                items > 0 && items <= NetSession.OutboxMaxItemsPerPeer);
            Check("OUTBOX-07: tiny-frame flood stayed under byte cap", bytes > 0 && bytes <= NetSession.OutboxMaxBytesPerPeer);
            Check("OUTBOX-07: tiny-frame slow peer stays connected", NetSession.PeerSenders.ContainsKey(peer));

            sender.Gate.Set();
            Check("OUTBOX-07: newest tiny frame survives item cap",
                WaitFor(() => sender.Delivered.Contains(flood - 1), 10000));
            Check("OUTBOX-07: oldest tiny frame dropped by item cap", !sender.Delivered.Contains(0));
        }
        finally
        {
            sender.Gate.Set();
            NetSession.DisconnectPeer(peer, "test cleanup");
            NetSession.StopOutbox();
        }
    }

    // ── VT205-07: High-очередь (World/Control) переполнилась — пир отключён ──
    private static void CheckHighLaneOverflowDisconnects()
    {
        const int peer = 9202;
        NetSession.StopOutbox();
        int[] closed = { 0 };
        int[] attempts = { 0 };
        try
        {
            NetSession.RegisterPeerDelegates(peer, new object(), (kind, payload) =>
            {
                Interlocked.Increment(ref attempts[0]);
                throw new LatencyTests.SnsSendLimitException();
            }, () => Interlocked.Increment(ref closed[0]), null, "outbox-test-high-overflow");

            string big = MpJson.Serialize(new NetMessage
            {
                Type = MsgType.BuildConfirmed,
                Reason = new string('x', 1000000)
            });
            byte[] bigBytes = Encoding.UTF8.GetBytes(big);
            for (int i = 0; i < 32 && NetSession.PeerSenders.ContainsKey(peer); i++)
            {
                NetSession.SendReliableWithRetry(peer, NetSession.FrameKindJson, bigBytes, blocking: false, context: "big-" + i);
            }
            Check("OUTBOX-07: high-lane overflow disconnects slow peer",
                !NetSession.PeerSenders.ContainsKey(peer) && closed[0] > 0);
            Check("OUTBOX-07: high-lane overflow stopped enqueueing early (attempts=" + attempts[0] + ")",
                attempts[0] <= 32);
        }
        finally
        {
            NetSession.PeerSenders.TryRemove(peer, out _);
            NetSession.PeerObjects.TryRemove(peer, out _);
            NetSession.StopOutbox();
        }
    }

    // ── VT205-08: кадр, отвергнутый SNS по размеру, дропается без разрыва соединения ──
    private static void CheckSnsRejectedFrameDropsWithoutDisconnect()
    {
        const int peer = 9203;
        NetSession.StopOutbox();
        int[] closed = { 0 };
        int[] calls = { 0 };
        var attempted = new ManualResetEventSlim(false);
        var followUp = new ManualResetEventSlim(false);
        try
        {
            NetSession.RegisterPeerDelegates(peer, new object(), (kind, payload) =>
            {
                Interlocked.Increment(ref calls[0]);
                attempted.Set();
                throw new SnsFrameRejectedException("SNS rejected frame (test)");
            }, () => Interlocked.Increment(ref closed[0]), null, "outbox-test-sns-reject");
            string ping = MpJson.Serialize(new NetMessage { Type = MsgType.Ping });
            NetSession.SendReliableWithRetry(peer, NetSession.FrameKindJson, Encoding.UTF8.GetBytes(ping),
                blocking: false, context: "rejected-frame");
            Check("SNS: rejected frame reached sender", attempted.Wait(3000));
            Thread.Sleep(100);
            Check("SNS: rejected frame dropped WITHOUT disconnect",
                closed[0] == 0 && NetSession.PeerSenders.ContainsKey(peer) && NetSession.PeerObjects.ContainsKey(peer));

            NetSession.PeerSenders[peer] = (kind, payload) => followUp.Set();
            NetSession.SendReliableWithRetry(peer, NetSession.FrameKindJson, Encoding.UTF8.GetBytes(ping),
                blocking: false, context: "after-reject");
            Check("SNS: connection still delivers frames after dropped one", followUp.Wait(3000));
            Check("SNS: 512KB frame-size boundary helper",
                !SteamPeerConnection.IsFrameTooLarge(SteamPeerConnection.MaxSnsFrameBytes)
                && SteamPeerConnection.IsFrameTooLarge(SteamPeerConnection.MaxSnsFrameBytes + 1));
        }
        finally
        {
            NetSession.DisconnectPeer(peer, "test cleanup");
            NetSession.StopOutbox();
        }
    }

    // ── VT205-08: социальный релей — allow-list канонических полей и байтовый потолок ──
    private static void CheckSocialRelaySanitization()
    {
        string poison = new string('Z', 600 * 1024);
        var look = new NetMessage
        {
            Type = MsgType.LookHere,
            ActorPlayerId = 7,
            PlayerName = "Alice",
            ActionX = 1.5f,
            ActionY = 2.5f,
            ActionZ = 3.5f,
            RenameName = poison,
            Reason = poison,
            LogText = poison,
            ChatText = poison,
            ContractActorGuid = "0123456789abcdef0123456789abcdef"
        };
        string lookJson = SocialRelay.SerializeSocialRelay(look);
        Check("RELAY-08: LookHere canonical json produced", !string.IsNullOrEmpty(lookJson));
        Check("RELAY-08: LookHere json is small (< 512KB, <= cap)",
            lookJson != null && Encoding.UTF8.GetByteCount(lookJson) <= SocialRelay.SocialRelayMaxBytes
            && SocialRelay.SocialRelayMaxBytes < 512 * 1024);
        Check("RELAY-08: LookHere extra fields dropped from wire",
            lookJson != null && !lookJson.Contains("RenameName") && !lookJson.Contains("LogText")
            && !lookJson.Contains("ChatText") && !lookJson.Contains("ContractActorGuid") && !lookJson.Contains(poison));
        NetMessage parsedLook = lookJson != null ? MpJson.Deserialize<NetMessage>(lookJson) : null;
        Check("RELAY-08: LookHere canonical fields preserved",
            parsedLook != null && parsedLook.Type == MsgType.LookHere && parsedLook.ActorPlayerId == 7
            && parsedLook.PlayerName == "Alice" && parsedLook.ActionX == 1.5f && parsedLook.ActionY == 2.5f
            && parsedLook.ActionZ == 3.5f && parsedLook.RenameName == null && parsedLook.Reason == null);

        var camera = new NetMessage
        {
            Type = MsgType.CameraPosition,
            ActorPlayerId = 9,
            PlayerName = "Bob",
            JoinAttemptId = "attempt-1",
            ActionX = 10f,
            ActionY = 20f,
            ActionZ = 30f,
            CameraDistance = 120f,
            RenameName = poison,
            FlattenTargets = new[] { 1, 2, 3 },
            TrackSegments = new[] { new TrackSegmentDto { X = 1 } }
        };
        string cameraJson = SocialRelay.SerializeSocialRelay(camera);
        NetMessage parsedCamera = cameraJson != null ? MpJson.Deserialize<NetMessage>(cameraJson) : null;
        Check("RELAY-08: CameraPosition canonical json has only allow-list",
            parsedCamera != null && parsedCamera.Type == MsgType.CameraPosition && parsedCamera.ActorPlayerId == 9
            && parsedCamera.JoinAttemptId == "attempt-1" && parsedCamera.ActionX == 10f && parsedCamera.ActionY == 20f
            && parsedCamera.ActionZ == 30f && parsedCamera.CameraDistance == 120f
            && parsedCamera.RenameName == null && parsedCamera.FlattenTargets == null && parsedCamera.TrackSegments == null);
        Check("RELAY-08: CameraPosition json small", cameraJson != null && cameraJson.Length <= SocialRelay.SocialRelayMaxBytes);

        var leaving = new NetMessage
        {
            Type = MsgType.PlayerLeaving,
            ActorPlayerId = 11,
            JoinAttemptId = "attempt-2",
            PlayerName = "Carol",
            RenameName = poison,
            Reason = poison,
            ActionX = 999f
        };
        string leavingJson = SocialRelay.SerializeSocialRelay(leaving);
        NetMessage parsedLeaving = leavingJson != null ? MpJson.Deserialize<NetMessage>(leavingJson) : null;
        Check("RELAY-08: PlayerLeaving canonical fields only",
            parsedLeaving != null && parsedLeaving.Type == MsgType.PlayerLeaving && parsedLeaving.ActorPlayerId == 11
            && parsedLeaving.JoinAttemptId == "attempt-2" && parsedLeaving.RenameName == null
            && parsedLeaving.Reason == null && parsedLeaving.ActionX == 0f);

        Check("RELAY-08: byte cap rejects oversized canonical frame",
            SocialRelay.SerializeSocialRelay(look, 16) == null && SocialRelay.SerializeSocialRelay(look, 100000) != null);
        Check("RELAY-08: non-social type is not canonicalized",
            !SocialRelay.IsSocialRelayType(MsgType.BuildIntent) && SocialRelay.CanonicalSocialRelay(new NetMessage { Type = MsgType.BuildIntent }) == null);

        var longName = new NetMessage { Type = MsgType.LookHere, ActorPlayerId = 7, PlayerName = new string('N', 100000) };
        NetMessage clipped = SocialRelay.CanonicalSocialRelay(longName);
        Check("RELAY-08: overlong PlayerName clipped on canonicalization",
            clipped != null && clipped.PlayerName != null && clipped.PlayerName.Length <= 64);
    }

    // ── VT205-07: liveness обновляется только валидным принятым кадром и только допущенному пиру ──
    private static float NowSeconds()
    {
        return (float)(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
    }

    private static void CheckStrictLiveness()
    {
        const int peer = 9301;
        var liveness = new PeerLivenessMonitor();
        bool priorHost = SharedState.Get<bool>("VTMP.IsHost");
        try
        {
            liveness.Clear();
            SharedState.Set("VTMP.IsHost", true);
            SessionWhitelist.ForgetPeer(peer);
            while (NetSession.TryDequeueInbox(out _)) { }
            NetSession.ResetInboundBudgets();
            var session = new NetSession();
            int generation = NetSession.CurrentGeneration;
            byte[] cursor = new byte[CursorPacket.Length];

            liveness.NoteConnected(peer, NowSeconds() - 100f);
            float idleBefore = liveness.IdleSeconds(peer, NowSeconds());
            session.DeliverFrame(peer, generation, 7, cursor);
            float idleAfter = liveness.IdleSeconds(peer, NowSeconds());
            Check("LIVENESS-07: unadmitted kind-7 cursor does NOT refresh liveness",
                idleBefore > 50f && idleAfter >= idleBefore);

            liveness.NoteConnected(peer, NowSeconds() - 100f);
            session.DeliverFrame(peer, generation, NetSession.FrameKindJson,
                Encoding.UTF8.GetBytes(MpJson.Serialize(new NetMessage { Type = MsgType.Hello, PlayerName = "x" })));
            float idleJson = liveness.IdleSeconds(peer, NowSeconds());
            Check("LIVENESS-07: unadmitted JSON frame does NOT refresh liveness", idleJson >= 50f);
            while (NetSession.TryDequeueInbox(out _)) { }

            liveness.NoteConnected(peer, NowSeconds() - 100f);
            session.DeliverFrame(peer, generation, 99, new byte[8]);
            Check("LIVENESS-07: unknown frame kind does NOT refresh liveness",
                liveness.IdleSeconds(peer, NowSeconds()) >= 50f);

            SessionWhitelist.MarkAdmitted(peer);
            liveness.NoteConnected(peer, NowSeconds() - 100f);
            session.DeliverFrame(peer, generation, 7, cursor);
            float idleAdmitted = liveness.IdleSeconds(peer, NowSeconds());
            Check("LIVENESS-07: admitted valid kind-7 DOES refresh liveness", idleAdmitted < 5f);

            liveness.NoteConnected(peer, NowSeconds() - 100f);
            session.DeliverFrame(peer, generation + 1, 7, cursor);
            Check("LIVENESS-07: stale-generation frame does NOT refresh liveness",
                liveness.IdleSeconds(peer, NowSeconds()) >= 50f);
        }
        finally
        {
            SessionWhitelist.ForgetPeer(peer);
            liveness.NoteGone(peer);
            liveness.Clear();
            while (NetSession.TryDequeueInbox(out _)) { }
            while (NetSession.CursorBinInbox.TryDequeue(out _)) { }
            NetSession.ResetInboundBudgets();
            SharedState.Set("VTMP.IsHost", priorHost);
        }
    }

    // ── Low: VT205-19/20/21/23/26/27/28 ──
    private static void CheckLowFixes()
    {
        // VT205-19: RX LogShare идёт по Dbg-ветке, а Dbg не попадает в ShareQueue.
        Check("LOW-19: LogShare is a noisy trace type", NetTrace.IsNoisy(MsgType.LogShare));
        bool previousShare = MpLog.ShareEnabled;
        try
        {
            string shareDir = Path.Combine(Path.GetTempPath(), "vtmp-shareq-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                MpLog.ResetFileSinkForTests();
                MpLog.LogDirectoryOverride = shareDir;
                MpLog.DisableShareAndClear();
                MpLog.ShareEnabled = true;
                var q = SharedState.GetOrCreate("VTMP.Log.ShareQueue",
                    () => new ConcurrentQueue<string>());
                MpLog.Dbg("RX LogShare probe (noisy path)");
                Check("LOW-19: noisy RX (Dbg) does not enqueue into ShareQueue", q.IsEmpty);
                MpLog.Info("RX info probe");
                Check("LOW-19: Info still enqueues into ShareQueue when sharing enabled", !q.IsEmpty);
                MpLog.DisableShareAndClear();
            }
            finally
            {
                MpLog.LogDirectoryOverride = null;
                MpLog.ResetFileSinkForTests();
                try { Directory.Delete(shareDir, recursive: true); } catch { }
            }
            var shareQueue = SharedState.GetOrCreate("VTMP.Log.ShareQueue",
                () => new ConcurrentQueue<string>());
            MpLog.DisableShareAndClear();

            // VT205-20: ResetToSolo (Tainted/ReloadGame/меню) гасит шаринг и чистит очередь.
            object priorRoleState = SharedState.Raw("VTMP.Session.RoleState");
            try
            {
                MpLog.ShareEnabled = true;
                shareQueue.Enqueue("stale-session-line");
                SessionController.ResetToSolo("outbox-security test");
                Check("LOW-20: ResetToSolo disables sharing and drops queued lines",
                    !MpLog.ShareEnabled && shareQueue.IsEmpty);
            }
            finally
            {
                SharedState.Set("VTMP.Session.RoleState", priorRoleState);
            }
        }
        finally
        {
            MpLog.DisableShareAndClear();
            MpLog.ShareEnabled = previousShare;
        }

        // VT205-21: redaction boundaries.
        string steamWho = MpLog.RedactSharedText("INBOUND-DROP peer who=s76561198012345678");
        Check("LOW-21: who=s<SteamID> redacted", !steamWho.Contains("76561198012345678"));
        string ipWho = MpLog.RedactSharedText("INBOUND-DROP peer who=i192.168.1.50");
        Check("LOW-21: who=i<IPv4> redacted", !ipWho.Contains("192.168.1.50"));
        string spaced = MpLog.RedactSharedText(@"prefix C:\Users\First Last\My Documents\secret.sav suffix");
        Check("LOW-21: Windows path with spaces redacted", !spaced.Contains("Last") && !spaced.Contains("secret.sav"));
        string macUsers = MpLog.RedactSharedText("loading /Users/first last/Library/secret.db done");
        Check("LOW-21: /Users path redacted", !macUsers.Contains("secret.db") && !macUsers.Contains("first last"));
        string profile = MpLog.RedactSharedText(@"copy %USERPROFILE%\AppData\Roaming\x.bin done");
        Check("LOW-21: %USERPROFILE% path redacted", !profile.Contains("AppData") && !profile.Contains("x.bin"));
        string guid = "0123456789abcdef0123456789abcdef";
        string dashed = "01234567-89ab-cdef-0123-456789abcdef";
        Check("LOW-21: 32-hex GUID redacted", !MpLog.RedactSharedText("guid=" + guid).Contains(guid));
        Check("LOW-21: dashed GUID redacted", !MpLog.RedactSharedText("guid=" + dashed).Contains(dashed));
        Check("LOW-21: ordinary text unchanged", MpLog.RedactSharedText("normal 123 message") == "normal 123 message");

        // VT205-23: SaveRequest throttle kind and window.
        Func<float> clock = HostRequestThrottle.Clock;
        try
        {
            HostRequestThrottle.Reset();
            float now = 100f;
            HostRequestThrottle.Clock = () => now;
            Check("LOW-23: SaveRequest throttle kind exists", HostRequestThrottle.SaveRequest > 23);
            Check("LOW-23: first SaveRequest allowed", HostRequestThrottle.Allow(4242, HostRequestThrottle.SaveRequest, 30f));
            now = 110f;
            Check("LOW-23: repeated SaveRequest inside window rejected",
                !HostRequestThrottle.Allow(4242, HostRequestThrottle.SaveRequest, 30f));
            now = 131f;
            Check("LOW-23: SaveRequest allowed after cooldown",
                HostRequestThrottle.Allow(4242, HostRequestThrottle.SaveRequest, 30f));
        }
        finally
        {
            HostRequestThrottle.Clock = clock;
            HostRequestThrottle.Reset();
        }

        // VT205-26: admitted set clearable per session and reset hook installed.
        const int admittedPeer = 9401;
        SessionWhitelist.MarkAdmitted(admittedPeer);
        bool admitted = SessionWhitelist.IsAdmitted(admittedPeer);
        SessionWhitelist.ClearAdmitted();
        Check("LOW-26: ClearAdmitted drops admitted marks", admitted && !SessionWhitelist.IsAdmitted(admittedPeer));
        string clientSession = ReadSource("src", "VoxelTycoonMP", "ModEntry", "ModEntry.ClientSession.cs");
        Check("LOW-26: ResetStaticSessionState clears admitted marks",
            clientSession.Contains("ResetOne(\"SessionWhitelistAdmitted\", SessionWhitelist.ClearAdmitted)"));
        string whitelistSrc = ReadSource("src", "VoxelTycoonMP", "Steam", "SessionWhitelist.cs");
        Check("LOW-26: whitelist removal forgets admission before async disconnect",
            whitelistSrc.Contains("ForgetPeer(peerKey);") && whitelistSrc.Contains("SendAdmissionDeniedAndDisconnect(peerKey, \"whitelist_removed\")"));

        // VT205-27: AutoDiscovery caps present.
        string discovery = ReadSource("src", "VoxelTycoonMP.Net", "Transport", "AutoDiscovery.cs");
        Check("LOW-27: discovery caps datagram/SessionId/peers",
            discovery.Contains("MaxDatagramBytes") && discovery.Contains("MaxSessionIdLength")
            && discovery.Contains("MaxPeers") && discovery.Contains("bytes.Length > MaxDatagramBytes")
            && discovery.Contains("PruneStalePeers(force: true)"));

        // VT205-28: trace + log line bounded/sanitized.
        string trace = NetTrace.Describe(new NetMessage
        {
            Type = MsgType.Hello,
            PlayerName = "evil\r\nFAKE-ENTRY\u001b[31m" + new string('q', 2000)
        });
        Check("LOW-28: NetTrace.Describe bounded and single-line",
            trace.Length <= 1024 && !trace.Contains('\n') && !trace.Contains('\r') && !trace.Contains('\u001b'));
        Check("LOW-28: Rename trace bounded/sanitized",
            !NetTrace.Describe(new NetMessage { Type = MsgType.Renamed, RenameName = "a\r\nb" + new string('z', 3000) }).Contains('\n'));

        string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vtmp-logsec-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        try
        {
            MpLog.ResetFileSinkForTests();
            MpLog.LogDirectoryOverride = tempDir;
            MpLog.Info("line-one\r\nFAKE-ENTRY\u001b[31m" + new string('L', 20000));
            string[] files = System.IO.Directory.GetFiles(tempDir, "mp-*.log");
            string content = files.Length > 0 ? ReadFileShared(files[0]) : "";
            string[] lines = content.Split('\n');
            bool sanitized = !content.Contains("FAKE-ENTRY\u001b") && content.Contains("line-one  FAKE-ENTRY")
                && !content.Contains("\r\nFAKE-ENTRY") && lines.Length < 20;
            bool bounded = lines.All(l => l.Length <= 4500);
            Check("LOW-28: log message sanitized (no CR/LF/ESC injection, bounded line)",
                files.Length > 0 && sanitized && bounded);
        }
        finally
        {
            MpLog.LogDirectoryOverride = null;
            MpLog.ResetFileSinkForTests();
            try { System.IO.Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static string ReadSource(params string[] parts)
    {
        string path = Path.Combine(FindRoot(), Path.Combine(parts));
        try { return System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path) : ""; }
        catch { return ""; }
    }

    private static string ReadFileShared(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch
        {
            return "";
        }
    }

    private static string FindRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            if (System.IO.File.Exists(System.IO.Path.Combine(dir, "src", "VoxelTycoonMP.csproj")))
            {
                return dir;
            }
            dir = System.IO.Path.GetDirectoryName(dir);
        }
        return System.IO.Directory.GetCurrentDirectory();
    }
}
