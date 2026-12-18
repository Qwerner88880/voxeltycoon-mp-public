using System;
using System.Collections.Generic;
using System.IO;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Совместимость модов хоста и гостя (ModCompatibility: сверка манифестов) и репликация состояния модов.
internal static class ModTests
{
    private static int _failed;

    public static int Run()
    {
        _failed = 0;
        Mods();
        _failed += ModFieldTests.Run();
        Console.WriteLine(_failed == 0 ? "MODS: ALL OK" : $"MODS: {_failed} FAILED");
        return _failed == 0 ? 0 : 1;
    }

    private static void Mods()
    {
        var local = new Dictionary<string, ModCompatibility.Entry>
        {
            ["p1"] = new ModCompatibility.Entry { Key = "p1", Title = "Buses", Fingerprint = "aaa" },
            ["p2"] = new ModCompatibility.Entry { Key = "p2", Title = "Trains", Fingerprint = "bbb" },
        };
        string[] manifest = ModCompatibility.Serialize("1.0", new List<ModCompatibility.Entry>
        {
            new ModCompatibility.Entry { Key = "p1", Title = "Buses", Fingerprint = "aaa" },
            new ModCompatibility.Entry { Key = "p2", Title = "Tr|ains", Fingerprint = "bbb" },
        });
        Check("mods: manifest round-trips and a title with a separator survives",
            ModCompatibility.TryParse(manifest, out string game, out var entries)
            && game == "1.0" && entries.Count == 2 && entries[1].Title == "Tr/ains");
        Check("mods: identical sets and game version are compatible", ModCompatibility.Compare(manifest, "1.0", local).Ok);

        var missing = ModCompatibility.Compare(manifest, "1.0", new Dictionary<string, ModCompatibility.Entry> { ["p1"] = local["p1"] });
        Check("mods: a pack the client does not have is reported by title", !missing.Ok && missing.Missing.Count == 1 && missing.Missing[0] == "Tr/ains");

        var changed = new Dictionary<string, ModCompatibility.Entry>
        {
            ["p1"] = new ModCompatibility.Entry { Key = "p1", Title = "Buses", Fingerprint = "zzz" },
            ["p2"] = local["p2"],
        };
        var different = ModCompatibility.Compare(manifest, "1.0", changed);
        Check("mods: a different version of the same pack is reported", !different.Ok && different.Different.Count == 1 && different.Different[0] == "Buses");
        Check("mods: a different game version is reported", ModCompatibility.Compare(manifest, "2.0", local).GameDiffers);
        Check("mods: an old host without a manifest does not block", ModCompatibility.Compare(null, "1.0", local).Ok);
        Check("mods: extra mods on the client are not a problem",
            ModCompatibility.Compare(ModCompatibility.Serialize("1.0", new List<ModCompatibility.Entry>()), "1.0", local).Ok);
    }

    private static void Check(string name, bool passed)
    {
        Console.WriteLine((passed ? "PASS " : "FAIL ") + name);
        if (!passed) _failed++;
    }
}
