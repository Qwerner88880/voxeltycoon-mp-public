using System;
using System.IO;

namespace PatchTest;

// Проверки, которым не нужны файлы игры: их же собирает hosttest и запускает GitHub.
internal static partial class TrackGuardTests
{
    /// <summary>Только проверки этого файла; полный набор — Run().</summary>
    public static int RunWithoutGame()
    {
        _failed = 0;
        CheckSourceGuards();
        return _failed;
    }

    private static int _failed;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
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
