using System;
using System.Linq;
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
        Check("rollback: nothing lost — outcome is full", MutationJournal.Outcome == RollbackOutcome.Full && MutationJournal.LossCount == 0);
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
        Check("rollback: incomplete — outcome is failed", MutationJournal.Outcome == RollbackOutcome.Failed);
        CheckGameMembers();
        // UI-free seam: полный MpTaint.Begin требует Unity/MpStrings и проверяется
        // source-level контрактом ниже; здесь проверяем блокировку/сброс состояния.
        MpTaint.Active = true;
        Check("T-7: incomplete rollback taints and blocks commands",
            MpTaint.Active && MpTaint.CommandsBlocked);
        Check("T-7: tainted world blocks deferred retry",
            !DeferredPolicy.ShouldRunRetry(MpTaint.CommandsBlocked, 1, 100f, 0f));
        MpTaint.Reset();
        Check("T-7: reset clears taint and unblocks commands",
            !MpTaint.Active && !MpTaint.CommandsBlocked);
        Check("T-7: after reset deferred retry is allowed again",
            DeferredPolicy.ShouldRunRetry(MpTaint.CommandsBlocked, 1, 100f, 0f));
        MutationJournal.Reset();
    }

    // Имена, которые мод берёт у игры отражением: переименование в обновлении сломало бы возврат построек молча
    private static void CheckGameMembers()
    {
        const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static
            | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        foreach (var field in typeof(RemovedBuilding).GetFields(all).Concat(typeof(RemovedPiece).GetFields(all)))
        {
            if (field.IsStatic && typeof(System.Reflection.MemberInfo).IsAssignableFrom(field.FieldType))
            {
                Check($"rollback: game member for {field.Name} exists", field.GetValue(null) != null);
            }
        }
    }
}
