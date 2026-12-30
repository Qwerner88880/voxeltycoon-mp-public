using System;
using System.IO;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// VT205-09/10/16/18: fail-closed journal notes/inverses, WireSync preflight и
// route-resync после Rejected. Набор детерминированный: исходники + чистые помощники,
// без Unity-мира и без вызова игровых setter'ов.
internal static class RollbackNotesTests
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

    private static void CheckSourceContracts()
    {
        string root = FindRoot();
        string routeEdit = Read(root, "src", "VoxelTycoonMP", "Vehicles", "Routes", "RouteEditSync.cs");
        string pending = Read(root, "src", "VoxelTycoonMP", "Core", "Pipeline", "PendingCommands.cs");
        string intents = Read(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Intents.cs");
        string misc = Read(root, "src", "VoxelTycoonMP", "Core", "Session", "MiscIntents.cs");
        string signal = Read(root, "src", "VoxelTycoonMP", "World", "SignalSync.cs");
        string rename = Read(root, "src", "VoxelTycoonMP", "World", "RenameSync.cs");
        string wire = Read(root, "src", "VoxelTycoonMP", "World", "WireSync.cs");
        string economy = Read(root, "src", "VoxelTycoonMP", "Economy", "EconomyIntents.cs");

        Check("VT205-09: route edit/rename/schedule paths mark the journal uncovered",
            routeEdit.Contains("MutationJournal.NoteUncovered(\"route edit; route/schedule not invertible\")")
            && routeEdit.Contains("MutationJournal.NoteUncovered(\"route rename; not invertible\")")
            && routeEdit.Contains("MutationJournal.NoteUncovered(\"route schedule; not invertible\")"));
        Check("VT205-09: both host schedule cleans use the tolerant helper, never raw Clean()",
            routeEdit.Contains("RouteSync.ReplaceTasks(vehicle, rootTasks)")
            && routeEdit.Contains("RouteSync.CleanScheduleTolerant(holder)")
            && !routeEdit.Contains("vehicle.Schedule.Clean()")
            && !routeEdit.Contains("holder.Schedule.Clean()"));
        Check("VT205-09: no Rejected after route Create — empty route is a partial failure",
            !routeEdit.Contains("if (sharedRoute.Vehicles.Count == 0)\n\t\t{\n\t\t\treturn ApplyResult.Rejected;")
            && routeEdit.Contains("MpOpContext.NotePartialApply(\"route_edit_failed\");\n\t\t\treturn ApplyResult.Applied;"));
        Check("VT205-09: unlink also marks the journal before mutating the route",
            economy.Contains("MutationJournal.NoteUncovered(\"route unlink; not invertible\")")
            && economy.IndexOf("MutationJournal.NoteUncovered(\"route unlink; not invertible\")", StringComparison.Ordinal)
                < economy.IndexOf("route.Unset(vehicle);", StringComparison.Ordinal));

        string[] intentNotes =
        {
            "device swap connections; not invertible",
            "connector filter; not invertible",
            "conveyor filter; not invertible",
            "storage item; not invertible",
            "vehicle unit storage; not invertible",
            "lab enabled; not invertible",
            "mine enabled; not invertible",
            "device state; not invertible",
            "replacement settings; not invertible",
            "storage link; not invertible",
        };
        bool allNotes = true;
        foreach (string note in intentNotes)
        {
            allNotes &= intents.Contains("MutationJournal.NoteUncovered(\"" + note + "\")");
        }
        Check("VT205-10: device/filter/storage/mine/replacement/link mark uncovered before mutation",
            allNotes);
        string[] failHandlers =
        {
            "HandleDeviceSwapIntent",
            "HandleFilterIntent",
            "HandleStorageItemIntent",
            "HandleVehicleUnitStorageIntent",
            "HandleMineEnabledIntent",
            "HandleDeviceIntent",
            "HandleReplacementSettingsIntent",
            "HandleStorageLinkIntent",
        };
        bool allFail = true;
        foreach (string handler in failHandlers)
        {
            allFail &= intents.Contains("MpOpContext.Fail(\"apply_error\", \"" + handler + "\", ex)");
        }
        Check("VT205-10: caught post-mutation failures in intents become Failed (not RejectApply)",
            allFail
            && !intents.Contains("apply_error: swap")
            && !intents.Contains("apply_error: filter")
            && !intents.Contains("apply_error: storage ")
            && !intents.Contains("apply_error: unit storage")
            && !intents.Contains("apply_error: mine")
            && !intents.Contains("apply_error: device")
            && !intents.Contains("apply_error: replacement settings"));
        Check("VT205-10: TNT and rail electrification mark uncovered before the first mutation",
            misc.Contains("MutationJournal.NoteUncovered(\"tnt explosion; not invertible\")")
            && misc.IndexOf("MutationJournal.NoteUncovered(\"tnt explosion; not invertible\")", StringComparison.Ordinal)
                < misc.IndexOf("TNT_Explode_Patch.Applying = true;", StringComparison.Ordinal)
            && misc.Contains("MutationJournal.NoteUncovered(\"rail electrification; not invertible\")")
            && misc.IndexOf("MutationJournal.NoteUncovered(\"rail electrification; not invertible\")", StringComparison.Ordinal)
                < misc.IndexOf("rails[i].ElectrificationMode = mode;", StringComparison.Ordinal));
        Check("VT205-10: signal place/remove marks uncovered and money failure is partial",
            signal.Contains("MutationJournal.NoteUncovered(\"signal place/remove; not invertible\")")
            && signal.IndexOf("MutationJournal.NoteUncovered(\"signal place/remove; not invertible\")", StringComparison.Ordinal)
                < signal.IndexOf("connection.Signal.Remove();", StringComparison.Ordinal)
            && signal.Contains("MpOpContext.NotePartialApply(\"apply_error: signal money failed\")"));
        Check("VT205-10: rename marks uncovered before applying the name",
            rename.Contains("MutationJournal.NoteUncovered(\"building rename; not invertible\")")
            && rename.IndexOf("MutationJournal.NoteUncovered(\"building rename; not invertible\")", StringComparison.Ordinal)
                < rename.IndexOf("ApplyName(building, name);", StringComparison.Ordinal));

        int ownershipCheckAt = wire.IndexOf("WirePairOwnershipAllowed(poleA, poleB, out ownershipReason)", StringComparison.Ordinal);
        int firstApplyOneAt = wire.IndexOf("if (ApplyOne(polesA[i], polesB[i]))", StringComparison.Ordinal);
        int applyOneDefAt = wire.IndexOf("private static bool ApplyOne(Building buildingA, Building buildingB)", StringComparison.Ordinal);
        string applyOneBody = applyOneDefAt >= 0 ? wire.Substring(applyOneDefAt) : string.Empty;
        Check("VT205-16: ownership preflight walks all pairs before the first ApplyOne",
            ownershipCheckAt >= 0 && firstApplyOneAt > ownershipCheckAt
            && wire.Contains("switch (DecideWireBatch(pairCount, unresolved, ownershipDenied))")
            && !applyOneBody.Contains("MpOpContext.Reject(")
            && applyOneBody.Contains("MutationJournal.NoteUncovered(\"wire; not invertible\")")
            && applyOneBody.IndexOf("MutationJournal.NoteUncovered(\"wire; not invertible\")", StringComparison.Ordinal)
                < applyOneBody.IndexOf("poleA.ConnectTo(poleB);", StringComparison.Ordinal));

        Check("VT205-18: rejected route ack (ack and summary) requests canonical resync",
            Count(pending, "pending.Kind == MsgType.RouteEditIntent || pending.Kind == MsgType.RouteUnlinkIntent") >= 2
            && pending.Contains("Type = MsgType.VehicleResyncRequest")
            && pending.Contains("RouteEditSync.ForgetDirty(vehicleIds)"));

        // Имя из конструктора маршрута — не переименование: отказ хоста на него через откат
        // выше стирал снимок нового маршрута гостя
        string setName = Read(root, "src", "VoxelTycoonMP.Patches", "Vehicles", "VehicleRoute_SetName_Patch.cs");
        int registeredAt = setName.IndexOf("if (!RouteEditSync.IsRegistered(__instance))", StringComparison.Ordinal);
        Check("route created by a guest is not reported as a rename of an empty route",
            registeredAt >= 0 && registeredAt < setName.IndexOf("net.SendToHost(", StringComparison.Ordinal));
    }

    private static string Read(string root, params string[] parts)
    {
        string path = root;
        foreach (string part in parts) path = Path.Combine(path, part);
        return File.ReadAllText(path).Replace("\r\n", "\n");
    }

    private static int Count(string text, string value)
    {
        int count = 0, at = 0;
        while ((at = text.IndexOf(value, at, StringComparison.Ordinal)) >= 0)
        {
            count++;
            at += value.Length;
        }
        return count;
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
