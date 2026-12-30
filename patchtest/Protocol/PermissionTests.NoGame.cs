using System;
using System.IO;
using System.Text.RegularExpressions;

namespace PatchTest;

// Проверки, которым не нужны файлы игры: их же собирает hosttest и запускает GitHub.
internal static partial class PermissionTests
{
    /// <summary>Только проверки этого файла; полный набор — Run().</summary>
    public static int RunWithoutGame()
    {
        _failed = 0;
        CheckHandleGateWiring();
        return _failed;
    }

    private static int _failed;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    private static void CheckHandleGateWiring()
    {
        string path = null;
        string folder = AppContext.BaseDirectory;
        for (int i = 0; i < 10 && folder != null && path == null; i++)
        {
            string candidate = Path.Combine(folder, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Dispatch.cs");
            if (File.Exists(candidate))
            {
                path = candidate;
            }
            folder = Directory.GetParent(folder)?.FullName;
        }
        Check("PERM: ModEntry.Dispatch.cs found for gate assertion", path != null);
        if (path == null)
        {
            return;
        }
        string source = File.ReadAllText(path);
        Match gate = Regex.Match(source,
            @"if\s*\(\s*HostApplySide\s*&&\s*!ReplayingJournal\s*\)\s*\{([\s\S]*?)\}");
        Check("PERM: Dispatch.Handle has HostApplySide && !ReplayingJournal gate", gate.Success);
        Check("PERM: Handle gate body calls PermissionDeniedReasonOf(msg.Type)",
            gate.Success && gate.Groups[1].Value.Contains("PermissionDeniedReasonOf(msg.Type)"));
    }
}
