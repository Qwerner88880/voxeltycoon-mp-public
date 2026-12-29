using System;
using System.IO;

namespace PatchTest;

// Проверки, которым не нужны файлы игры: их же собирает hosttest и запускает GitHub.
internal static partial class PlayerBugTests
{
    /// <summary>Только проверки этого файла; полный набор — Run().</summary>
    public static int RunWithoutGame()
    {
        _failed = 0;
        CheckHqLevelIsResent();
        return _failed;
    }

    private static int _failed;

    private static void Check(string name, bool ok, string detail = null)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name + (detail != null ? " :: " + detail : ""));
        if (!ok) _failed++;
    }

    private static string Source(string relative)
    {
        string dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "tools", "verify_all.cmd")))
        {
            dir = Directory.GetParent(dir)?.FullName;
        }
        return File.ReadAllText(Path.Combine(dir ?? ".", relative)).Replace("\r\n", "\n");
    }

    private static void CheckHqLevelIsResent()
    {
        string state = Source("src/VoxelTycoonMP/World/WorldStateSync/WorldStateSync.cs");
        int add = state.IndexOf("dto.HqLevels.Add(headquarters.Level);", StringComparison.Ordinal);
        int dedupe = state.IndexOf("_lastHqLevel.TryGetValue(", StringComparison.Ordinal);
        Check("HQ: уровень уходит с каждой посылкой, до проверки «не изменился»", add > 0 && dedupe > add);
    }
}
