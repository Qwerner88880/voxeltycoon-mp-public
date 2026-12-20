using System;
using System.Collections;
using System.IO;
using System.Reflection;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace PatchTest;

// T-6: RemovalAnalysisRequest/RemovalConfirm — дорогие команды, поэтому throttle
// стоит в начале обработчиков до DeserializePayload/ValidateRemoval; отказ
// обязан идти через MpOpContext.Reject, чтобы CompleteHostOperation отправил ack.
internal static class RemovalThrottleTests
{
    private static int _failed;
    private static float _now;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- Removal request throttle --");
        Func<float> savedClock = HostRequestThrottle.Clock;
        NetSession savedNet = ModEntry.Net;
        bool savedHost = SharedState.Get<bool>("VTMP.IsHost");
        bool savedActive = SharedState.Get<bool>("VTMP.IsActive");
        try
        {
            HostRequestThrottle.Clock = () => _now;
            HostRequestThrottle.Reset();
            CheckThrottleClock();
            CheckSourceWiring();
            CheckReasonId();
            CheckHandlerReject();
            CheckIdempotentDuplicate();
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  removal throttle suite crashed: " + ex);
            return 1;
        }
        finally
        {
            MpOpContext.EndOp();
            HostRequestThrottle.Reset();
            HostRequestThrottle.Clock = savedClock;
            ModEntry.Net = savedNet;
            SharedState.Set("VTMP.IsHost", savedHost);
            SharedState.Set("VTMP.IsActive", savedActive);
            OperationStreams.OnWorldStarted();
        }
    }

    private static void CheckThrottleClock()
    {
        const int peer = 88031;
        _now = 1000f;
        HostRequestThrottle.Reset();
        Check("THROTTLE: analysis first allowed",
            HostRequestThrottle.Allow(peer, HostRequestThrottle.RemovalAnalysis, 10f));
        _now += 9.9f;
        Check("THROTTLE: analysis rejected inside 10s",
            !HostRequestThrottle.Allow(peer, HostRequestThrottle.RemovalAnalysis, 10f));
        _now += 0.2f;
        Check("THROTTLE: analysis allowed after 10s",
            HostRequestThrottle.Allow(peer, HostRequestThrottle.RemovalAnalysis, 10f));
        Check("THROTTLE: confirm has separate kind",
            HostRequestThrottle.Allow(peer, HostRequestThrottle.RemovalConfirm, 5f));
        _now += 4.9f;
        Check("THROTTLE: confirm rejected inside 5s",
            !HostRequestThrottle.Allow(peer, HostRequestThrottle.RemovalConfirm, 5f));
        _now += 0.2f;
        Check("THROTTLE: confirm allowed after 5s",
            HostRequestThrottle.Allow(peer, HostRequestThrottle.RemovalConfirm, 5f));
        Check("THROTTLE: peer 0 is not limited",
            HostRequestThrottle.Allow(0, HostRequestThrottle.RemovalAnalysis, 10f)
            && HostRequestThrottle.Allow(0, HostRequestThrottle.RemovalAnalysis, 10f));
    }

    private static void CheckSourceWiring()
    {
        string root = FindRoot();
        string path = Path.Combine(root, "src", "VoxelTycoonMP", "World", "RemovalFlow", "RemovalFlow.Host.cs");
        string source = File.ReadAllText(path);
        string analysis = ExtractMethod(source, "public static void OnAnalysisRequest(NetMessage msg, int peerKey)");
        string confirm = ExtractMethod(source, "public static void OnConfirm(NetMessage msg, int peerKey)");
        Check("SOURCE: OnAnalysisRequest found", analysis != null);
        Check("SOURCE: OnConfirm found", confirm != null);
        if (analysis == null || confirm == null)
        {
            return;
        }
        Check("SOURCE: analysis throttle rejects+returns before DeserializePayload/ValidateRemoval",
            InOrder(analysis, "HostRequestThrottle.Allow(peerKey, HostRequestThrottle.RemovalAnalysis, 10f)",
                "MpOpContext.Reject(\"removal_rate_limited\")", "return;", "DeserializePayload(",
                "ValidateRemoval("));
        Check("SOURCE: confirm throttle rejects+returns before plan/DeserializePayload/ValidateRemoval",
            InOrder(confirm, "HostRequestThrottle.Allow(peerKey, HostRequestThrottle.RemovalConfirm, 5f)",
                "MpOpContext.Reject(\"removal_rate_limited\")", "return;", "RemovalPlanStore.Get(",
                "DeserializePayload(", "ValidateRemoval("));
    }

    private static void CheckReasonId()
    {
        int code = RejectReasonCodes.CodeOf("removal_rate_limited");
        Check("REASON: removal_rate_limited is a wire reason id", code > 0);
        Check("REASON: id round-trips", RejectReasonCodes.IdOf(code) == "removal_rate_limited");
        FieldInfo mapField = typeof(MpStrings).GetField("_reasonIdToKey",
            BindingFlags.NonPublic | BindingFlags.Static);
        var map = mapField?.GetValue(null) as IDictionary;
        Check("REASON: removal_rate_limited has localization mapping",
            map != null && map.Contains("removal_rate_limited")
            && (string)map["removal_rate_limited"] == "mp_reason_removal_rate_limited");
    }

    private static void CheckHandlerReject()
    {
        const int peer = 88031;
        ModEntry.Net = new NetSession();
        SharedState.Set("VTMP.IsHost", true);
        SharedState.Set("VTMP.IsActive", true);
        _now = 2000f;
        HostRequestThrottle.Reset();
        Check("HANDLER: analysis slot pre-consumed",
            HostRequestThrottle.Allow(peer, HostRequestThrottle.RemovalAnalysis, 10f));
        MpOpContext.BeginOp(2001, peer, 1, "removal-throttle-analysis", 0);
        RemovalFlow.OnAnalysisRequest(new NetMessage
        {
            Type = MsgType.RemovalAnalysisRequest,
            RequestId = 1,
            RemovalKind = 0,
            PayloadJson = ""
        }, peer);
        Check("HANDLER: analysis throttled via command reject",
            MpOpContext.RejectedThisOp && MpOpContext.RejectReason == "removal_rate_limited");
        MpOpContext.EndOp();

        _now = 3000f;
        HostRequestThrottle.Reset();
        Check("HANDLER: confirm slot pre-consumed",
            HostRequestThrottle.Allow(peer, HostRequestThrottle.RemovalConfirm, 5f));
        MpOpContext.BeginOp(2002, peer, 1, "removal-throttle-confirm", 0);
        RemovalFlow.OnConfirm(new NetMessage
        {
            Type = MsgType.RemovalConfirm,
            PlanId = 0,
            RequestId = 1
        }, peer);
        Check("HANDLER: confirm throttled via command reject",
            MpOpContext.RejectedThisOp && MpOpContext.RejectReason == "removal_rate_limited");
        MpOpContext.EndOp();
    }

    private static void CheckIdempotentDuplicate()
    {
        const int peer = 88032;
        const string nonce = "removal-throttle-duplicate";
        const long seq = 42;
        OperationStreams.OnWorldStarted();
        OperationStreams.RegisterPeer(peer, nonce);
        string hash = OperationStreams.HashOf("{\"removal\":42}");
        Check("IDEMPOTENCE: first operation proceeds",
            OperationStreams.Begin(peer, nonce, seq, hash, out _) == OperationStreams.Verdict.Proceed);
        int reasonCode = RejectReasonCodes.CodeOf("removal_rate_limited");
        long worldBefore = OperationStreams.WorldSeq;
        OperationStreams.Complete(peer, nonce, seq, false, out _, reasonCode);
        Check("IDEMPOTENCE: rejected outcome stores reason and does not advance world",
            OperationStreams.ReasonOf(peer, nonce, seq) == reasonCode
            && OperationStreams.WorldSeq == worldBefore);
        Check("IDEMPOTENCE: same OpSeq/hash returns previous rejected result",
            OperationStreams.Begin(peer, nonce, seq, hash, out _) == OperationStreams.Verdict.DuplicateRejected
            && OperationStreams.ReasonOf(peer, nonce, seq) == reasonCode);
    }

    private static bool InOrder(string body, params string[] needles)
    {
        int at = 0;
        foreach (string needle in needles)
        {
            int found = body.IndexOf(needle, at, StringComparison.Ordinal);
            if (found < 0) return false;
            at = found + needle.Length;
        }
        return true;
    }

    private static string ExtractMethod(string source, string signature)
    {
        int start = source.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0) return null;
        int open = source.IndexOf('{', start);
        if (open < 0) return null;
        int depth = 0;
        bool inString = false, escaped = false, lineComment = false, blockComment = false;
        for (int i = open; i < source.Length; i++)
        {
            char c = source[i];
            char next = i + 1 < source.Length ? source[i + 1] : '\0';
            if (lineComment)
            {
                if (c == '\n') lineComment = false;
                continue;
            }
            if (blockComment)
            {
                if (c == '*' && next == '/') { blockComment = false; i++; }
                continue;
            }
            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '/' && next == '/') { lineComment = true; i++; continue; }
            if (c == '/' && next == '*') { blockComment = true; i++; continue; }
            if (c == '"') { inString = true; continue; }
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return source.Substring(open, i - open + 1);
            }
        }
        return null;
    }

    private static string FindRoot()
    {
        string folder = AppContext.BaseDirectory;
        while (folder != null)
        {
            if (File.Exists(Path.Combine(folder, "tools", "verify_all.cmd"))) return folder;
            folder = Directory.GetParent(folder)?.FullName;
        }
        throw new InvalidOperationException("repo root not found");
    }
}
