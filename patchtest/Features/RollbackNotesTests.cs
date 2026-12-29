using System;
using System.IO;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// VT205-09/10/16/18: fail-closed journal notes/inverses, WireSync preflight и
// route-resync после Rejected. Набор детерминированный: исходники + чистые помощники,
// без Unity-мира и без вызова игровых setter'ов.
internal static partial class RollbackNotesTests
{

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- VT205 rollback notes / preflight / route resync --");
        try
        {
            CheckJournalFailsClosed();
            CheckWireBatchPreflight();
            CheckRouteResyncHelpers();
            CheckSourceContracts();
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  rollback notes suite crashed: " + ex);
            return 1;
        }
        finally
        {
            MutationJournal.Reset();
            MpTaint.Reset();
        }
    }

    private static void CheckJournalFailsClosed()
    {
        MutationJournal.Reset();
        MutationJournal.Open();
        MutationJournal.NoteInvertibleTestProbe();
        MutationJournal.NoteUncovered("VT205 test: not invertible");
        Check("VT205: NoteUncovered makes even a covered journal non-rollbackable",
            !MutationJournal.Usable && !MutationJournal.Rollback());

        MutationJournal.Open();
        MutationJournal.NoteUncovered("VT205 test: uncovered-only mutation");
        Check("VT205: empty journal with uncovered mutation never reports an honest rollback",
            !MutationJournal.Rollback());
        MutationJournal.Reset();

        MutationJournal.Open();
        MutationJournal.NoteInvertibleTestProbe();
        Check("VT205: covered journal without uncovered notes is still rollbackable",
            MutationJournal.Usable && MutationJournal.Rollback());
        MutationJournal.Reset();
    }

    private static void CheckWireBatchPreflight()
    {
        Check("VT205-16: valid multi-pair batch is applied",
            WireSync.DecideWireBatch(2, 0, false) == WireSync.WireBatchDecision.Apply);
        Check("VT205-16: foreign pair rejects the whole batch before any mutation",
            WireSync.DecideWireBatch(2, 0, true) == WireSync.WireBatchDecision.Reject);
        Check("VT205-16: ownership denial wins over unresolved pair",
            WireSync.DecideWireBatch(2, 1, true) == WireSync.WireBatchDecision.Reject);
        Check("VT205-16: unresolved pair defers the whole batch (no partial apply)",
            WireSync.DecideWireBatch(2, 1, false) == WireSync.WireBatchDecision.Defer);
        Check("VT205-16: empty batch is not applied",
            WireSync.DecideWireBatch(0, 0, false) == WireSync.WireBatchDecision.Defer);
    }

    private static void CheckRouteResyncHelpers()
    {
        var edit = new NetMessage
        {
            Type = MsgType.RouteEditIntent,
            Route = new RouteDto { VehicleIds = new[] { 7, 9, 7, 0 } }
        };
        int[] editIds = RouteEditSync.ResyncVehicleIds(edit);
        Check("VT205-18: RouteEditIntent resync keeps unique non-zero vehicle ids",
            editIds.Length == 2 && editIds[0] == 7 && editIds[1] == 9);

        var unlink = new NetMessage { Type = MsgType.RouteUnlinkIntent, VehicleId = 5 };
        int[] unlinkIds = RouteEditSync.ResyncVehicleIds(unlink);
        Check("VT205-18: RouteUnlinkIntent resync targets its vehicle",
            unlinkIds.Length == 1 && unlinkIds[0] == 5);

        var nameOnly = new NetMessage
        {
            Type = MsgType.RouteEditIntent,
            Route = new RouteDto { Id = 3, VehicleIds = Array.Empty<int>() }
        };
        Check("VT205-18: name-only route edit has no direct vehicle ids",
            RouteEditSync.ResyncVehicleIds(nameOnly).Length == 0);
        Check("VT205-18: unrelated messages produce no route resync",
            RouteEditSync.ResyncVehicleIds(new NetMessage { Type = MsgType.BuildIntent }).Length == 0
            && RouteEditSync.ResyncVehicleIds(null).Length == 0
            && RouteEditSync.ResyncVehicleIds(new NetMessage { Type = MsgType.RouteUnlinkIntent }).Length == 0);
    }
}
