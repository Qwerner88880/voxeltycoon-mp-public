using System;
using System.IO;

namespace PatchTest;

// Проверки, которым не нужны файлы игры: их же собирает hosttest и запускает GitHub.
internal static partial class RemovalThrottleTests
{
    /// <summary>Только проверки этого файла; полный набор — Run().</summary>
    public static int RunWithoutGame()
    {
        _failed = 0;
        CheckSourceWiring();
        return _failed;
    }

    private static int _failed;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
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
