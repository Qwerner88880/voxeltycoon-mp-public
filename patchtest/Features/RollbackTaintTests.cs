using System;
using System.IO;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// T-7: семантика журнала мутаций и taint-лестницы; реальный CompleteHostOperation
// дополнительно проверяется source-level контрактом (Unity-мир в patchtest недоступен).
internal static partial class RollbackTaintTests
{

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
}
