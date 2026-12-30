using System;
using System.Collections.Generic;
using System.IO;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;
using Steamworks;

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
        // подписка из окна: номер мода берётся из ключа пака, локальный мод хоста в Workshop не ищется
        Check("mods: a workshop pack is offered, a local one is not",
            missing.Workshop.Count == 0 && Workshop("3355667788").Count == 1 && Workshop("3355667788")[0].Id == 3355667788UL
            && Workshop("my_mod").Count == 0 && Workshop("12").Count == 0 && Workshop("-3355667788").Count == 0);
        Check("mods: the manifest is kept for the second check", missing.HostManifest == manifest);
        Check("mods: steam state: only a settled item counts as installed",
            WorkshopMods.StepOf(1 | 4) == WorkshopMods.Step.Installed && WorkshopMods.StepOf(1 | 4 | 8) == WorkshopMods.Step.Downloading
            && WorkshopMods.StepOf(1 | 16) == WorkshopMods.Step.Downloading && WorkshopMods.StepOf(1 | 4 | 32) == WorkshopMods.Step.Downloading
            && WorkshopMods.StepOf(1) == WorkshopMods.Step.Downloading);
        CheckSubscribeState();
        CheckFailedDownload();
        CheckHintAfterInstall();
        Check("mods: a different game version is reported", ModCompatibility.Compare(manifest, "2.0", local).GameDiffers);
        Check("mods: an old host without a manifest does not block", ModCompatibility.Compare(null, "1.0", local).Ok);
        Check("mods: extra mods on the client are not a problem",
            ModCompatibility.Compare(ModCompatibility.Serialize("1.0", new List<ModCompatibility.Entry>()), "1.0", local).Ok);
    }

    private static List<WorkshopMods.Item> Workshop(string packKey)
    {
        return ModCompatibility.Compare(ModCompatibility.Serialize("1.0", new List<ModCompatibility.Entry>
        {
            new ModCompatibility.Entry { Key = packKey, Title = "Mod", Fingerprint = "aaa" },
        }), "1.0", new Dictionary<string, ModCompatibility.Entry>()).Workshop;
    }

    private static void CheckSubscribeState()
    {
        var items = new List<WorkshopMods.Item> { new() { Id = 1 }, new() { Id = 2 } };
        var mods = new WorkshopMods(items);
        bool closedWhileChecking = !mods.CanSubscribe;
        items[0].Step = WorkshopMods.Step.Offered;
        bool closedUntilAllChecked = !mods.CanSubscribe;
        items[1].Step = WorkshopMods.Step.NotFound;
        Check("mods: the button opens only after Steam named every mod", closedWhileChecking && closedUntilAllChecked && mods.CanSubscribe);
        items[0].Step = WorkshopMods.Step.NotFound;
        Check("mods: nothing to subscribe to, nothing to recheck", !mods.CanSubscribe && !mods.AllInstalled);
    }

    private static void CheckFailedDownload()
    {
        // подписка есть, загрузка сорвалась: в состоянии остаётся «ждёт обновления», повторить можно только по ответу Steam
        var game = new AppId_t(1050);
        var items = new List<WorkshopMods.Item> { new() { Id = 7, Step = WorkshopMods.StepOf(1 | 8) }, new() { Id = 8, Step = WorkshopMods.Step.Installed } };
        var mods = new WorkshopMods(items);
        mods.OnDownloaded(Downloaded(1051, 7, EResult.k_EResultFail), game);
        mods.OnDownloaded(Downloaded(1050, 9, EResult.k_EResultFail), game);
        mods.OnDownloaded(Downloaded(1050, 8, EResult.k_EResultFail), game);
        mods.OnDownloaded(Downloaded(1050, 7, EResult.k_EResultOK), game);
        Check("mods: an answer about another game, another mod or a success fails nothing",
            !mods.CanSubscribe && items[0].Step == WorkshopMods.Step.Downloading && items[1].Step == WorkshopMods.Step.Installed);
        mods.OnDownloaded(Downloaded(1050, 7, EResult.k_EResultNoConnection), game);
        Check("mods: the button is active again after a failed download",
            items[0].Step == WorkshopMods.Step.Failed && mods.CanSubscribe && !mods.AllInstalled);
    }

    private static DownloadItemResult_t Downloaded(uint game, ulong id, EResult result)
    {
        return new DownloadItemResult_t { m_unAppID = new AppId_t(game), m_nPublishedFileId = new PublishedFileId_t(id), m_eResult = result };
    }

    private static void CheckHintAfterInstall()
    {
        const string hostFiles = "mp_mods_host_files_hint", hostOlder = "mp_mods_host_older_hint";
        Check("mods: a local mod that differs comes from the host, not from the Workshop",
            HintAfterInstall(missing: false, ("my_local_mod", WorkshopMods.Step.Checking)) == hostFiles);
        Check("mods: a local mod still missing comes from the host too",
            HintAfterInstall(missing: true, ("my_local_mod", WorkshopMods.Step.Checking)) == hostFiles);
        Check("mods: the host is older only when every mod that differs is the latest one",
            HintAfterInstall(missing: false, ("3355667788", WorkshopMods.Step.Installed)) == hostOlder
            && HintAfterInstall(missing: false, ("3355667788", WorkshopMods.Step.Installed), ("my_local_mod", WorkshopMods.Step.Checking)) == hostFiles
            && HintAfterInstall(missing: false, ("3355667788", WorkshopMods.Step.Installed), ("3355667799", WorkshopMods.Step.NotFound)) == hostFiles);
    }

    private static string HintAfterInstall(bool missing, params (string Key, WorkshopMods.Step Step)[] mods)
    {
        var report = new ModCompatibility.Report();
        var before = new List<WorkshopMods.Item>();
        foreach (var (key, step) in mods)
        {
            report.Add(key, key, missing);
            if (WorkshopMods.TryParseId(key, out ulong id))
            {
                before.Add(new WorkshopMods.Item { Id = id, Step = step });
            }
        }
        WorkshopMods.CarrySteps(before, report.Workshop);
        return MpModsWindow.NoteKey(report, canSubscribe: true, afterInstall: true);
    }

    private static void Check(string name, bool passed)
    {
        Console.WriteLine((passed ? "PASS " : "FAIL ") + name);
        if (!passed) _failed++;
    }
}
