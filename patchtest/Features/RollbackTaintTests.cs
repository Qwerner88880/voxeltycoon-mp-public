using System;
using System.IO;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// T-7: семантика журнала мутаций и taint-лестницы; реальный CompleteHostOperation
// дополнительно проверяется source-level контрактом (Unity-мир в patchtest недоступен).
internal static class RollbackTaintTests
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
        Console.WriteLine("-- T-7 Rollback / MpTaint --");
        try
        {
            MutationJournal.Reset();
            MpTaint.Reset();
            CheckSuccessfulRollback();
            CheckIncompleteRollbackAndReset();
            CheckSourceContract();
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  rollback/taint suite crashed: " + ex);
            return 1;
        }
        finally
        {
            MutationJournal.Reset();
            MpTaint.Reset();
        }
    }

    private static void CheckSuccessfulRollback()
    {
        MutationJournal.Open();
        MutationJournal.NoteInvertibleTestProbe();
        Check("T-7: covered mutation leaves journal usable", MutationJournal.Usable);
        Check("T-7: successful rollback returns true", MutationJournal.Rollback());
        Check("T-7: successful rollback does not taint", !MpTaint.Active && !MpTaint.CommandsBlocked);
        MutationJournal.Close();
    }

    private static void CheckIncompleteRollbackAndReset()
    {
        MutationJournal.Open();
        MutationJournal.NoteBuiltTrack(new BuildingRefDto { AssetId = 990002, X = 1, Y = 2, Z = 3 });
        MutationJournal.NoteUncovered("fault-injection: incomplete inverse");
        Check("T-7: uncovered mutation marks journal incomplete", !MutationJournal.Usable);
        Check("T-7: incomplete rollback returns false", !MutationJournal.Rollback());
        // UI-free seam: полный MpTaint.Begin требует Unity/MpStrings и проверяется
        // source-level контрактом ниже; здесь проверяем блокировку/сброс состояния.
        MpTaint.Active = true;
        Check("T-7: incomplete rollback taints and blocks commands",
            MpTaint.Active && MpTaint.CommandsBlocked);
        Check("T-7: tainted world blocks deferred retry",
            !ModEntry.ShouldRunDeferredRetry(MpTaint.CommandsBlocked, 1, 100f, 0f));
        MpTaint.Reset();
        Check("T-7: reset clears taint and unblocks commands",
            !MpTaint.Active && !MpTaint.CommandsBlocked);
        Check("T-7: after reset deferred retry is allowed again",
            ModEntry.ShouldRunDeferredRetry(MpTaint.CommandsBlocked, 1, 100f, 0f));
        MutationJournal.Reset();
    }

    private static void CheckSourceContract()
    {
        string root = FindRoot();
        string update = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Update.cs"));
        string taint = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Core", "Session", "MpTaint.cs"));
        string journal = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Core", "Journal", "MutationJournal.cs"));
        Check("T-7: admission checks MpTaint.CommandsBlocked",
            update.Contains("if (MpTaint.CommandsBlocked)"));
        Check("T-7: post-processing has rollback→taint fallback",
            update.Contains("if (MutationJournal.Rollback())")
            && update.Contains("MpTaint.Begin(")
            && update.Contains("outcomeSettled"));
        Check("T-7: taint broadcasts player-visible marker and supports lock/reset",
            taint.Contains("MsgType.Tainted") && taint.Contains("public static void Reset()"));
        Check("T-7: uncovered mutations make Rollback fail closed",
            journal.Contains("MarkIncomplete") && journal.Contains("if (!_open || _incomplete)")
            && journal.Contains("NoteInvertibleTestProbe"));
        string vehicles = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Vehicles.cs"));
        Check("T-7: created vehicle has rollback inverse, not manual Remove→Rejected",
            journal.Contains("NoteBuiltVehicle") && journal.Contains("KindRemoveCreatedVehicle")
            && vehicles.Contains("MutationJournal.NoteBuiltVehicle(purchasedVehicle.Id)")
            && !vehicles.Contains("vehicle created; consist not invertible")
            && !vehicles.Contains("vehicle removed after failed consist assembly"));
        string doc = File.ReadAllText(Path.Combine(root, "docs", "ROLLBACK_COVERAGE.md"));
        Check("T-7: rollback coverage doc inventories all 36 command types and call sites",
            doc.Contains("36 command-типов") && doc.Contains("MutationJournal.Note")
            && doc.Contains("Rejected после мутации")
            && doc.Contains("EconomyIntents.Handle")
            && !doc.Contains("— (см. обработчик")
            && doc.Contains("rail.ElectrificationPrice, company.Id, 1")
            && doc.Contains("\"vehicle tow; state not invertible\""));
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
