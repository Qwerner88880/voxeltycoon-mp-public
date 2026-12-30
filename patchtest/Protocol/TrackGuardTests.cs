using System;
using System.IO;
using System.Reflection;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace PatchTest;

// VT205-03/VT205-04 (v205 audit): mismatch-standing снос в TrackSync.Apply обязан идти
// через preflight владения/родителя/журнала; вложенный TrackBuildConfirmed внутри
// RemovalAnalysisRequest/RemovalConfirm обязан проверяться по праву Tracks, caps,
// TrackFloodGuard и ModeMigration до применения. Детерминированные проверки: отказы
// происходят ДО обращения к миру (Unity-менеджеры не создаются).
internal static class TrackGuardTests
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
        Console.WriteLine("-- Track mismatch + nested removal payload guards (VT205-03/04) --");
        Func<float> savedThrottleClock = HostRequestThrottle.Clock;
        Func<float> savedFloodClock = TrackFloodGuard.Clock;
        NetSession savedNet = ModEntry.Net;
        bool savedHost = SharedState.Get<bool>("VTMP.IsHost");
        bool savedActive = SharedState.Get<bool>("VTMP.IsActive");
        bool savedTracks = Permissions.Tracks;
        string savedMode = CompanyRegistry.Mode;
        bool savedBlocked = SetMutationsBlocked(false);
        try
        {
            HostRequestThrottle.Clock = () => _now;
            TrackFloodGuard.Clock = () => _now;
            CompanyRegistry.Mode = "coop";
            ModEntry.Net = new NetSession();
            SharedState.Set("VTMP.IsHost", true);
            SharedState.Set("VTMP.IsActive", true);

            CheckNestedPermissionAtAnalysis();
            CheckNestedCapsAtAnalysis();
            CheckKindMismatchAtAnalysis();
            CheckMigrationAtAnalysis();
            CheckFloodAtAnalysis();
            CheckPermissionRevokedAtConfirm();
            CheckCapsAtConfirm();
            CheckFloodAtConfirm();
            CheckNestedFloodDedupe();
            CheckNestedHelper();
            CheckSourceGuards();
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  track guard suite crashed: " + ex);
            return 1;
        }
        finally
        {
            MpOpContext.EndOp();
            HostRequestThrottle.Reset();
            HostRequestThrottle.Clock = savedThrottleClock;
            TrackFloodGuard.Reset();
            TrackFloodGuard.Clock = savedFloodClock;
            SetMutationsBlocked(savedBlocked);
            Permissions.Tracks = savedTracks;
            CompanyRegistry.Mode = savedMode;
            ModEntry.Net = savedNet;
            SharedState.Set("VTMP.IsHost", savedHost);
            SharedState.Set("VTMP.IsActive", savedActive);
            RemovalPlanStore.Clear();
            HostPeerRegistry.Clear();
            OperationStreams.OnWorldStarted();
        }
    }

    private static bool SetMutationsBlocked(bool blocked)
    {
        FieldInfo field = typeof(ModeMigration).GetField("_mutationsBlocked",
            BindingFlags.NonPublic | BindingFlags.Static);
        if (field == null)
        {
            throw new InvalidOperationException("ModeMigration._mutationsBlocked not found");
        }
        bool old = (bool)field.GetValue(null);
        field.SetValue(null, blocked);
        return old;
    }

    private static string OneSegmentJson()
    {
        return MpJson.Serialize(new NetMessage
        {
            Type = MsgType.TrackBuildConfirmed,
            TrackKind = TrackKind.Rail,
            TrackSegments = new[]
            {
                new TrackSegmentDto
                {
                    AssetId = 1, X = 10, Y = 2, Z = 10, Rotation = 0, TrackType = 0
                }
            },
            OperationId = (1L << 40) | 7
        });
    }

    private static string EmptyTrackPayloadJson()
    {
        return MpJson.Serialize(new NetMessage { Type = MsgType.TrackBuildConfirmed });
    }

    private static string OverCapSegmentsJson()
    {
        var segments = new TrackSegmentDto[8193];
        for (int i = 0; i < segments.Length; i++)
        {
            segments[i] = new TrackSegmentDto { AssetId = 1, X = i, Y = 2, Z = 0, Rotation = 0, TrackType = 0 };
        }
        return MpJson.Serialize(new NetMessage
        {
            Type = MsgType.TrackBuildConfirmed,
            TrackKind = TrackKind.Rail,
            TrackSegments = segments
        });
    }

    private static string OverCapFlattenJson()
    {
        var flatten = new int[8193];
        return MpJson.Serialize(new NetMessage
        {
            Type = MsgType.TrackBuildConfirmed,
            TrackKind = TrackKind.Rail,
            FlattenTargets = flatten
        });
    }

    private static void Analyze(int peer, int requestId, byte kind, string payloadJson, string failure)
    {
        _now = 10000f + requestId;
        HostRequestThrottle.Reset();
        RemovalPlanStore.Clear();
        MpOpContext.EndOp();
        MpOpContext.BeginOp(5000 + requestId, peer, 1, "nonce-" + peer, 0);
        HostPeerRegistry.Open(peer, "TrackGuard", "nonce-" + peer);
        RemovalFlow.OnAnalysisRequest(new NetMessage
        {
            Type = MsgType.RemovalAnalysisRequest,
            RemovalKind = kind,
            PayloadJson = payloadJson,
            RequestId = requestId,
            JoinNonce = "nonce-" + peer
        }, peer);
        Check(failure + ": command rejected", MpOpContext.RejectedThisOp);
        Check(failure + ": no plan created", RemovalPlanStore.FindByRequest(null, requestId) == null);
        Check(failure + ": outcome recorded as Rejected",
            RemovalPlanStore.TryGetOutcomeByRequest(peer, "nonce-" + peer, requestId, out var outcome)
            && outcome == ApplyResult.Rejected);
    }

    private static void CheckNestedPermissionAtAnalysis()
    {
        const int peer = 88401;
        Permissions.Tracks = false;
        Analyze(peer, 101, RemovalPlanStore.KindTrackRebuild, OneSegmentJson(), "VT205-04 analysis Tracks=false");
        Check("VT205-04 analysis Tracks=false: reason no_rights_tracks", MpOpContext.RejectReason == "no_rights_tracks");
        Permissions.Tracks = true;
    }

    private static void CheckNestedCapsAtAnalysis()
    {
        const int peer = 88402;
        Permissions.Tracks = true;
        Analyze(peer, 102, RemovalPlanStore.KindTrackRebuild, OverCapSegmentsJson(),
            "VT205-04 analysis 8193 TrackSegments");
        Check("VT205-04 analysis 8193 TrackSegments: rejected before applying", MpOpContext.RejectedThisOp);
        Analyze(peer, 103, RemovalPlanStore.KindTrackRebuild, OverCapFlattenJson(),
            "VT205-04 analysis 8193 FlattenTargets");
        Check("VT205-04 analysis 8193 FlattenTargets: rejected before applying", MpOpContext.RejectedThisOp);
    }

    private static void CheckKindMismatchAtAnalysis()
    {
        const int peer = 88403;
        Permissions.Tracks = true;
        // внешний вид сноса при вложенном TrackBuildConfirmed
        Analyze(peer, 104, RemovalPlanStore.KindDemolish, OneSegmentJson(), "VT205-04 analysis kind mismatch");
        Check("VT205-04 analysis kind mismatch: reason apply_error", MpOpContext.RejectReason == "apply_error");
    }

    private static void CheckMigrationAtAnalysis()
    {
        const int peer = 88404;
        Permissions.Tracks = true;
        SetMutationsBlocked(true);
        try
        {
            Analyze(peer, 105, RemovalPlanStore.KindTrackRebuild, OneSegmentJson(),
                "VT205-04 analysis ModeMigration.MutationsBlocked");
            Check("VT205-04 analysis migration block: reason no_rights_tracks",
                MpOpContext.RejectReason == "no_rights_tracks");
        }
        finally
        {
            SetMutationsBlocked(false);
        }
    }

    private static void CheckFloodAtAnalysis()
    {
        const int peer = 88405;
        Permissions.Tracks = true;
        _now = 20000f;
        TrackFloodGuard.Reset();
        DrainFloodBucket(peer);
        Analyze(peer, 106, RemovalPlanStore.KindTrackRebuild, EmptyTrackPayloadJson(),
            "VT205-04 analysis TrackFloodGuard");
        Check("VT205-04 analysis flood: reason track_rate_limited", MpOpContext.RejectReason == "track_rate_limited");
    }

    private static void CheckPermissionRevokedAtConfirm()
    {
        const int peer = 88406;
        const string nonce = "confirm-revoked";
        Permissions.Tracks = true;
        _now = 30000f;
        RemovalPlanStore.Clear();
        HostRequestThrottle.Reset();
        var plan = RemovalPlanStore.Create(peer, null, RemovalPlanStore.KindTrackRebuild, OneSegmentJson(),
            Array.Empty<BuildingRefDto>(), new OperationImpact.RemovalReport(), 201, nonce);
        Permissions.Tracks = false;
        Confirm(peer, plan.PlanId, 201, nonce);
        Check("VT205-04 confirm after Tracks revoked: rejected", MpOpContext.RejectedThisOp);
        Check("VT205-04 confirm after Tracks revoked: reason no_rights_tracks",
            MpOpContext.RejectReason == "no_rights_tracks");
        Check("VT205-04 confirm after Tracks revoked: plan outcome Rejected",
            RemovalPlanStore.TryGetOutcome(plan.PlanId, out var outcome) && outcome == ApplyResult.Rejected
            && RemovalPlanStore.Get(plan.PlanId, peer) == null);
        Permissions.Tracks = true;
    }

    private static void CheckCapsAtConfirm()
    {
        const int peer = 88407;
        const string nonce = "confirm-caps";
        Permissions.Tracks = true;
        _now = 40000f;
        RemovalPlanStore.Clear();
        HostRequestThrottle.Reset();
        var plan = RemovalPlanStore.Create(peer, null, RemovalPlanStore.KindTrackRebuild, OverCapFlattenJson(),
            Array.Empty<BuildingRefDto>(), new OperationImpact.RemovalReport(), 202, nonce);
        Confirm(peer, plan.PlanId, 202, nonce);
        Check("VT205-04 confirm over-cap payload: rejected", MpOpContext.RejectedThisOp);
        Check("VT205-04 confirm over-cap payload: plan outcome Rejected",
            RemovalPlanStore.TryGetOutcome(plan.PlanId, out var outcome) && outcome == ApplyResult.Rejected);
    }

    private static void CheckFloodAtConfirm()
    {
        const int peer = 88408;
        const string nonce = "confirm-flood";
        Permissions.Tracks = true;
        _now = 50000f;
        TrackFloodGuard.Reset();
        RemovalPlanStore.Clear();
        HostRequestThrottle.Reset();
        var plan = RemovalPlanStore.Create(peer, null, RemovalPlanStore.KindTrackRebuild, EmptyTrackPayloadJson(),
            Array.Empty<BuildingRefDto>(), new OperationImpact.RemovalReport(), 203, nonce);
        DrainFloodBucket(peer);
        Confirm(peer, plan.PlanId, 203, nonce);
        Check("VT205-04 confirm flood: rejected", MpOpContext.RejectedThisOp);
        Check("VT205-04 confirm flood: reason track_rate_limited", MpOpContext.RejectReason == "track_rate_limited");
        Check("VT205-04 confirm flood: plan outcome Rejected",
            RemovalPlanStore.TryGetOutcome(plan.PlanId, out var outcome) && outcome == ApplyResult.Rejected);
    }

    private static void Confirm(int peer, int planId, int requestId, string nonce)
    {
        HostRequestThrottle.Reset();
        MpOpContext.EndOp();
        MpOpContext.BeginOp(6000 + requestId, peer, 1, nonce, 0);
        RemovalFlow.OnConfirm(new NetMessage
        {
            Type = MsgType.RemovalConfirm,
            PlanId = planId,
            RequestId = requestId,
            JoinNonce = nonce
        }, peer);
    }

    // выжигает Ops-ведро пира: 40 операций по 0 сегментов при замороженных часах
    private static void DrainFloodBucket(int peer)
    {
        for (int i = 0; i < 40; i++)
        {
            TrackFloodGuard.TryConsume(peer, new NetMessage());
        }
    }

    private static void CheckNestedHelper()
    {
        Permissions.Tracks = false;
        string denied = RemovalFlow.NestedPayloadDeniedReason(
            new NetMessage { Type = MsgType.TrackBuildConfirmed }, RemovalPlanStore.KindTrackRebuild, out var reason);
        Check("VT205-04 helper: Tracks=false -> no_rights_tracks",
            denied == "no_rights_tracks" && reason == "no_rights_tracks");
        Permissions.Tracks = true;
        string mismatch = RemovalFlow.NestedPayloadDeniedReason(
            new NetMessage { Type = MsgType.TrackBuildConfirmed }, RemovalPlanStore.KindDemolish, out reason);
        Check("VT205-04 helper: kind mismatch -> apply_error", mismatch == "apply_error");
        string cap = RemovalFlow.NestedPayloadDeniedReason(
            new NetMessage { Type = MsgType.TrackBuildConfirmed, TrackSegments = new TrackSegmentDto[8193] },
            RemovalPlanStore.KindTrackRebuild, out reason);
        Check("VT205-04 helper: 8193 segments -> apply_error", cap == "apply_error");
        string demolishCap = RemovalFlow.NestedPayloadDeniedReason(
            new NetMessage { Type = MsgType.DemolishConfirmed, Obstacles = new BuildingRefDto[4097] },
            RemovalPlanStore.KindDemolish, out reason);
        Check("VT205-04 helper: DemolishConfirmed Obstacles over cap -> apply_error", demolishCap == "apply_error");
        string ok = RemovalFlow.NestedPayloadDeniedReason(
            new NetMessage { Type = MsgType.TrackBuildConfirmed, TrackSegments = new TrackSegmentDto[10] },
            RemovalPlanStore.KindTrackRebuild, out reason);
        Check("VT205-04 helper: small valid track payload allowed", ok == null);
    }

    private static void CheckNestedFloodDedupe()
    {
        const int peer = 88409;
        _now = 60000f;
        TrackFloodGuard.Reset();
        var forged = new NetMessage { OpSeq = 777 };
        Check("VT205-04 flood: direct op charges", TrackFloodGuard.TryConsume(peer, forged));
        Check("VT205-04 flood: direct retry with same OpSeq is free", TrackFloodGuard.TryConsume(peer, forged));
        Check("VT205-04 flood: nested payload cannot reuse charged OpSeq for free",
            TrackFloodGuard.TryConsumeNested(peer, forged));
        int remaining = 0;
        while (TrackFloodGuard.TryConsume(peer, new NetMessage()))
        {
            remaining++;
        }
        Check("VT205-04 flood: nested payload charged its own op (38 left, not 39)", remaining == 38);
    }

    private static void CheckSourceGuards()
    {
        string root = FindRoot();
        string trackSync = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "World", "TrackSync", "TrackSync.cs"));
        string segments = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "World", "TrackSync", "TrackSync.Segments.cs"));
        string host = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "World", "RemovalFlow", "RemovalFlow.Host.cs"));
        string lifecycle = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Lifecycle.cs"));

        string apply = ExtractMethod(trackSync, "public static void Apply(NetMessage msg, Company company)");
        Check("VT205-03 SOURCE: Apply preflights mismatch pieces before RemoveSegments",
            apply != null && InOrder(apply, "MismatchedSegmentsAllowed(msg, company)", "RemoveSegments(msg.RemovedSegments)"));
        string preflight = ExtractMethod(trackSync, "private static bool MismatchedSegmentsAllowed(NetMessage msg, Company company)");
        Check("VT205-03 SOURCE: mismatch preflight rejects Parent and validates removal",
            preflight != null && preflight.Contains("Parent != null") && preflight.Contains("OperationImpact.ValidateRemoval")
            && preflight.Contains("MpOpContext.Reject("));
        string mismatch = ExtractMethod(segments, "private static bool RemoveMismatchedSegment(Building existing, TrackSegmentDto trackSegmentDto, Company company)");
        Check("VT205-03 SOURCE: RemoveMismatchedSegment checks ownership",
            mismatch != null && mismatch.Contains("OwnershipPolicy.CanModify") && mismatch.Contains("Parent != null"));
        Check("VT205-03 SOURCE: RemoveMismatchedSegment journals removal",
            mismatch != null && mismatch.Contains("MutationJournal.NoteRemovedTrack")
            && mismatch.Contains("MutationJournal.NoteUncovered"));
        Check("VT205-03 SOURCE: BuildSegmentsInner passes company to mismatch removal",
            segments.Contains("RemoveMismatchedSegment(standing, segment, company)"));

        string analysis = ExtractMethod(host, "public static void OnAnalysisRequest(NetMessage msg, int peerKey)");
        string confirm = ExtractMethod(host, "public static void OnConfirm(NetMessage msg, int peerKey)");
        Check("VT205-04 SOURCE: analysis checks nested payload before CollectTargets/Apply",
            analysis != null && InOrder(analysis, "NestedPayloadDeniedReason(payload, kind",
                "CollectTargetsFromPayload(payload)", "ApplyPayloadChecked(kind, payloadJson)"));
        Check("VT205-04 SOURCE: analysis TrackFloodGuard before ApplyPayloadChecked",
            analysis != null && InOrder(analysis, "TrackFloodGuard.TryConsumeNested(peerKey, payload)",
                "ApplyPayloadChecked(kind, payloadJson)"));
        Check("VT205-04 SOURCE: confirm checks nested payload before CollectTargets",
            confirm != null && InOrder(confirm, "NestedPayloadDeniedReason(payload, plan.Kind",
                "CollectTargetsFromPayload(payload)"));
        Check("VT205-04 SOURCE: confirm TrackFloodGuard before ApplyPayloadChecked",
            confirm != null && InOrder(confirm, "TrackFloodGuard.TryConsumeNested(peerKey, payload)",
                "ApplyPayloadChecked(plan.Kind, plan.PayloadJson)"));
        string helper = ExtractMethod(host, "internal static string NestedPayloadDeniedReason(NetMessage payload, byte kind, out string reportReason)");
        Check("VT205-04 SOURCE: nested payload helper checks Tracks, mode migration and host caps",
            helper != null && helper.Contains("Permissions.Tracks") && helper.Contains("ModeMigration.MutationsBlocked")
            && helper.Contains("ModEntry.CheckHostCommandGate(payload)"));
        string collect = ExtractMethod(host, "private static List<Building> CollectTargetsFromPayload(NetMessage payload)");
        Check("VT205-04 SOURCE: CollectTargetsFromPayload batch-resolves (no per-item FindByRef)",
            collect != null && !collect.Contains("BuildCapture.FindByRef(")
            && Count(collect, "BuildCapture.FindByRefs(") + Count(collect, "TrackSync.FindSegments(") >= 3);
        Check("VT205-04 SOURCE: track rebuild applier re-checks Tracks/mode migration",
            lifecycle.Contains("REMOVAL-APPLY-DENIED: track payload without Tracks right or during mode migration"));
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

    private static int Count(string text, string value)
    {
        int count = 0, at = 0;
        while ((at = text.IndexOf(value, at, StringComparison.Ordinal)) >= 0)
        {
            count++;
            at += value.Length;
        }
        return count;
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
