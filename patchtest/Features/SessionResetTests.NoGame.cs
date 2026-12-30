using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace PatchTest;

// Проверки, которым не нужны файлы игры: их же собирает hosttest и запускает GitHub.
internal static partial class SessionResetTests
{
    /// <summary>Только проверки этого файла; полный набор — Run().</summary>
    public static int RunWithoutGame()
    {
        _failed = 0;
        CheckSharedStateTypePolicy();
        CheckLoaderForwardsLifecycle();
        CheckSessionInventoryDoc();
        return _failed;
    }

    private static int _failed;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    private static void CheckSharedStateTypePolicy()
    {
        string root = FindRoot();
        var allowedGets = new HashSet<string>(StringComparer.Ordinal)
        {
            "Action", "Action<byte[], int>", "Dictionary<long, int[]>", "Transform",
            "bool", "double", "float", "int", "long", "string"
        };
        var allowedNewRoots = new HashSet<string>(StringComparer.Ordinal)
        {
            "Action", "Func", "ValueTuple"
        };
        var unknownGets = new List<string>();
        var unknownNews = new List<string>();
        int files = 0;
        foreach (string file in Directory.GetFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            files++;
            string source = File.ReadAllText(file);
            foreach (Match match in Regex.Matches(source, @"SharedState\.(?:Get|GetOrCreate)<"))
            {
                int i = match.Index + match.Length;
                int depth = 1;
                int j = i;
                while (j < source.Length && depth > 0)
                {
                    if (source[j] == '<') depth++;
                    else if (source[j] == '>') depth--;
                    j++;
                }
                string type = Regex.Replace(source.Substring(i, Math.Max(0, j - i - 1)), @"\s+", " ").Trim();
                if (!allowedGets.Contains(type))
                {
                    unknownGets.Add(file.Substring(root.Length).TrimStart('\\', '/') + ": " + type);
                }
            }
            foreach (Match match in Regex.Matches(source, @"SharedState\.Set\("))
            {
                int i = match.Index + match.Length;
                int depth = 1;
                int j = i;
                bool inString = false;
                bool escaped = false;
                while (j < source.Length && depth > 0)
                {
                    char c = source[j];
                    if (inString)
                    {
                        if (escaped) escaped = false;
                        else if (c == '\\') escaped = true;
                        else if (c == '"') inString = false;
                    }
                    else if (c == '"') inString = true;
                    else if (c == '(') depth++;
                    else if (c == ')') depth--;
                    j++;
                }
                string args = source.Substring(i, Math.Max(0, j - i - 1));
                foreach (Match made in Regex.Matches(args, @"\bnew\s+([A-Za-z_][\w\.]*)"))
                {
                    string type = made.Groups[1].Value;
                    int dot = type.LastIndexOf('.');
                    string simple = dot >= 0 ? type.Substring(dot + 1) : type;
                    if (!allowedNewRoots.Contains(simple))
                    {
                        unknownNews.Add(file.Substring(root.Length).TrimStart('\\', '/') + ": " + type);
                    }
                }
            }
        }
        Check("SHARED: source files scanned", files > 0);
        Check("SHARED: all Get/GetOrCreate types are BCL or shared engine handles",
            unknownGets.Count == 0);
        foreach (string unknown in unknownGets)
        {
            Console.WriteLine("    unexpected SharedState type: " + unknown);
        }
        Check("SHARED: inline Set(new ...) types are BCL", unknownNews.Count == 0);
        foreach (string unknown in unknownNews)
        {
            Console.WriteLine("    unexpected SharedState.Set type: " + unknown);
        }
    }

    // Выпуск идёт через общий загрузчик: событие игры, которое он не передал, в моде молча не сработает
    private static void CheckLoaderForwardsLifecycle()
    {
        string root = FindRoot();
        string loader = File.ReadAllText(Path.Combine(root, "loader", "VoxelTycoonMP.Loader", "Loader.cs"));
        int worldEntry = loader.IndexOf("class VersionedModEntry", StringComparison.Ordinal);
        string menuShell = loader.Substring(0, worldEntry);
        string worldShell = loader.Substring(worldEntry);
        var lost = new List<string>();
        int found = 0;
        void Compare(string file, string shell)
        {
            foreach (Match match in Regex.Matches(File.ReadAllText(file), @"protected override void (\w+)\("))
            {
                found++;
                string name = match.Groups[1].Value;
                if (!shell.Contains("(impl, \"" + name + "\")")
                    || !Regex.IsMatch(shell, @"protected override void " + name + @"\("))
                {
                    lost.Add(Path.GetFileName(file) + ": " + name);
                }
            }
        }
        string mod = Path.Combine(root, "src", "VoxelTycoonMP");
        foreach (string file in Directory.GetFiles(Path.Combine(mod, "ModEntry"), "*.cs"))
        {
            Compare(file, worldShell);
        }
        Compare(Path.Combine(mod, "Core", "Session", "MainMenuEntry.cs"), menuShell);
        Check("LOADER: lifecycle events of the mod found", found >= 10);
        Check("LOADER: every lifecycle event of the mod is forwarded", lost.Count == 0);
        foreach (string name in lost)
        {
            Console.WriteLine("    not forwarded: " + name);
        }
    }

    private static string FindRoot()
    {
        string folder = AppContext.BaseDirectory;
        while (folder != null)
        {
            if (File.Exists(Path.Combine(folder, "tools", "verify_all.cmd")))
            {
                return folder;
            }
            folder = Directory.GetParent(folder)?.FullName;
        }
        throw new InvalidOperationException("repo root not found");
    }

    private static void CheckSessionInventoryDoc()
    {
        string root = FindRoot();
        string[] baseline = File.ReadAllLines(Path.Combine(root, "tools", "static_state_baseline.txt"));
        string doc = File.ReadAllText(Path.Combine(root, "docs", "SESSION_STATE_ISOLATION.md"));
        int missing = 0;
        int names = 0;
        foreach (string raw in baseline)
        {
            string name = raw.Trim();
            if (name.Length == 0) continue;
            names++;
            int dot = name.LastIndexOf('.');
            string type = dot > 0 ? name.Substring(0, dot) : name;
            string field = dot > 0 ? name.Substring(dot + 1) : name;
            if (!doc.Contains("`" + type + "`") || !doc.Contains("`" + field + "`"))
            {
                missing++;
            }
        }
        Check("T-13: session inventory has " + names + " baseline names", names > 0);
        Check("T-13: session inventory doc covers all baseline static fields", missing == 0);
        Check("T-13: inventory doc states actual baseline count", doc.Contains(names + " имён"));
    }
}
