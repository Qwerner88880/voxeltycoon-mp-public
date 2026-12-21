using System;
using System.Diagnostics;
using System.IO;
using VoxelTycoonMP.Net;

namespace PatchTest;

// T-11: пути сейвов не выходят за SavesDirectory и не проходят через symlink/junction.
internal static class SavePathTests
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
        Console.WriteLine("-- T-11 Save path / reparse policy --");
        string baseDir = Path.Combine(Path.GetTempPath(), "vtmp-t11-" + Guid.NewGuid().ToString("N"));
        string root = Path.Combine(baseDir, "saves");
        string outside = Path.Combine(baseDir, "outside");
        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(root, "ok.sav"), "x");
            Directory.CreateDirectory(Path.Combine(root, "sub"));
            Check("T-11: ordinary filename resolves under root",
                SaveSync.ResolveSavePathUnder(root, "ok.sav") != null);
            Check("T-11: nested filename resolves under root",
                SaveSync.ResolveSavePathUnder(root, Path.Combine("sub", "ok.sav")) != null);
            Check("T-11: ../ traversal rejected",
                SaveSync.ResolveSavePathUnder(root, Path.Combine("..", "outside", "evil.sav")) == null);
            Check("T-11: nested ../ traversal rejected",
                SaveSync.ResolveSavePathUnder(root, Path.Combine("sub", "..", "..", "outside", "evil.sav")) == null);
            Check("T-11: absolute outside filename rejected",
                SaveSync.ResolveSavePathUnder(root, Path.Combine(outside, "evil.sav")) == null);

            // Junction создаётся без прав администратора на Windows; если ОС не умеет — не маскируем.
            string junction = Path.Combine(root, "junction");
            bool made = false;
            try
            {
                var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c mklink /J \"" + junction + "\" \"" + outside + "\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                p?.WaitForExit(10000);
                made = p != null && p.ExitCode == 0 && Directory.Exists(junction);
            }
            catch (Exception) { made = false; }
            if (made)
            {
                Check("T-11: directory junction inside root is rejected",
                    SaveSync.ResolveSavePathUnder(root, Path.Combine("junction", "evil.sav")) == null);
            }
            else
            {
                Console.WriteLine("  SKIP  T-11: junction creation unavailable (no confirmation of reparse behavior)");
            }
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  save-path suite crashed: " + ex);
            return 1;
        }
        finally
        {
            try { Directory.Delete(baseDir, true); } catch (Exception) { }
        }
    }
}
