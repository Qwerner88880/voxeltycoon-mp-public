using System;
using System.IO;

namespace PatchTest;

// Проверки, которым не нужны файлы игры: их же собирает hosttest и запускает GitHub.
internal static partial class RollbackTaintTests
{
    /// <summary>Только проверки этого файла; полный набор — Run().</summary>
    public static int RunWithoutGame()
    {
        _failed = 0;
        CheckSourceContract();
        return _failed;
    }

    private static int _failed;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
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
        string retry = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Core", "Deferred", "HostDeferredCommands.cs"));
        int finish = retry.IndexOf("FinishRetry(cmd, handledOk, ref settled);");
        int abandon = retry.IndexOf("AbandonRetry(cmd, settled, ex);");
        int close = retry.IndexOf("MutationJournal.Close();");
        Check("T-7: a deferred retry that fails after applying is rolled back or tainted and always closes the journal",
            finish > 0 && abandon > finish && close > abandon && retry.IndexOf("MutationJournal.Close();", close + 1) < 0
            && retry.Contains("if (!settled)"));
        Check("T-7: taint broadcasts player-visible marker and supports lock/reset",
            taint.Contains("MsgType.Tainted") && taint.Contains("public static void Reset()"));
        Check("T-7: uncovered mutations make Rollback fail closed",
            journal.Contains("MarkIncomplete") && journal.Contains("if (!_open || _incomplete)")
            && journal.Contains("NoteInvertibleTestProbe"));
        string removed = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Core", "Journal", "RemovedBuilding.cs"));
        Check("rollback: removed buildings come back through the game's own save reader, in current formats",
            removed.Contains("manager.Read(reader)") && removed.Contains("CurrentFormats()") && removed.Contains("manager.GenerateId() < lastId"));
        Check("rollback: an open save and a suppressed city sync are put back as they were",
            removed.Contains("SwitchSerializer(opened)") && removed.Contains("SuppressRestore = suppressRestore"));
        string piece = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Core", "Journal", "RemovedPiece.cs"));
        Check("rollback: a pole comes back with its wires, not through a recipe it does not have",
            piece.Contains("WireSync.Connect(pole, other)") && piece.Contains("losses.Add($\"wire of ") && !removed.Contains("root is Pole"));
        Check("rollback: routes to a demolished station are forgotten before it comes back under the same id",
            removed.IndexOf("InvalidateDelayedRoutes()") is var forget and > 0 && forget < removed.IndexOf("Read(manager, missing);"));
        string impact = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Core", "Pipeline", "OperationImpact.cs"));
        Check("removal: a station with a vehicle on its own tracks is refused, as in the game",
            impact.Contains("child is Track { CanBeRemovedSafe: false } || HasOccupiedTracks(child)"));
        string wires = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "World", "WireSync.cs"));
        Check("wires: a wire known to one pole only is completed, and only the badge failure is tolerated",
            wires.Contains("FindWire(poleA, poleB).HasValue && FindWire(poleB, poleA).HasValue") && wires.Contains("when (pole._wires.Contains(wire))"));
        int freed = piece.IndexOf("DestroyImmediate(_place.Building.gameObject)", StringComparison.Ordinal);
        Check("rollback: a station gets its own stop back, not a second one with the same name",
            freed > 0 && piece.IndexOf("BuildingExtraSync.ApplyLocation(building", StringComparison.Ordinal) > freed);
        Check("rollback: a lossy rollback is never announced as a full one",
            journal.Contains("Outcome == RollbackOutcome.Partial") && journal.Contains("mp_action_rolled_back_partly")
            && removed.Contains("another one stands in its place") && removed.Contains("ReferenceEquals(ticket.Route.TargetStation, station)") && !update.Contains("mp_action_failed_rolled_back"));
        string vehicles = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Vehicles", "VehicleCommands.cs"));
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
