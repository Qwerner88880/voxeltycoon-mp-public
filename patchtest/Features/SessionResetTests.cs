using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace PatchTest;

// D-5: FlattenUndoStore в AppDomain-слоте обязан быть BCL-словарём, а не
// классом мода. D-15: ResetStaticSessionState не должен обрывать остальные
// сбросы исключением одного шага; сам сброс проверяется на представителях.
internal static class SessionResetTests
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
        Console.WriteLine("-- SessionReset / FlattenUndoStore --");
        try
        {
            CheckFlattenUndoStoreIsBcl();
            CheckResetStepIsolation();
            CheckActualResetClearsRepresentativeState();
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  session reset suite crashed: " + ex);
            return 1;
        }
    }

    private static void CheckFlattenUndoStoreIsBcl()
    {
        TrackBuildSync.Reset();
        try
        {
            TrackBuildSync.FlattenUndoStore.Add(101, new[] { 1, 2, 3 });
            object raw = SharedState.Raw("VTMP.TrackFlattenUndo");
            Check("RESET: flatten undo slot is a BCL Dictionary", raw is Dictionary<long, int[]>);
            Check("RESET: flatten undo slot is not a mod type",
                raw != null && raw.GetType().Assembly == typeof(Dictionary<long, int[]>).Assembly);
            int[] first = TrackBuildSync.FlattenUndoStore.Take(101);
            Check("RESET: flatten undo round-trips",
                first != null && first.Length == 3 && first[0] == 1 && first[2] == 3);
            Check("RESET: flatten undo Take removes record",
                TrackBuildSync.FlattenUndoStore.Take(101) == null);

            for (long id = 201; id <= 217; id++)
            {
                TrackBuildSync.FlattenUndoStore.Add(id, new[] { (int)id, 0, 0 });
            }
            Check("RESET: flatten undo keeps capacity 16 and evicts oldest",
                TrackBuildSync.FlattenUndoStore.Take(201) == null
                && TrackBuildSync.FlattenUndoStore.Take(217) != null);
            TrackBuildSync.FlattenUndoStore.Add(301, new[] { 1, 2, 3 });
            TrackBuildSync.Reset();
            Check("RESET: TrackBuildSync.Reset clears flatten undo store",
                TrackBuildSync.FlattenUndoStore.Take(301) == null);
        }
        finally
        {
            TrackBuildSync.Reset();
        }
    }

    private static void CheckResetStepIsolation()
    {
        bool escaped = false;
        int nextRan = 0;
        try
        {
            ModEntry.RunResetStep("test-throw", () => throw new InvalidOperationException("probe"));
            ModEntry.RunResetStep("test-next", () => nextRan++);
        }
        catch (Exception)
        {
            escaped = true;
        }
        Check("RESET: one failed step does not escape", !escaped);
        Check("RESET: next step still runs after failed step", nextRan == 1);
    }

    private static void CheckActualResetClearsRepresentativeState()
    {
        FieldInfo joinField = typeof(ModEntry).GetField("_joinGateBuffer",
            BindingFlags.NonPublic | BindingFlags.Static);
        var joinBuffer = (IDictionary)joinField?.GetValue(null);
        MethodInfo reset = typeof(ModEntry).GetMethod("ResetStaticSessionState",
            BindingFlags.NonPublic | BindingFlags.Static);
        Check("RESET: reset hooks found", joinField != null && joinBuffer != null && reset != null);
        if (joinField == null || joinBuffer == null || reset == null)
        {
            return;
        }
        joinBuffer[88002] = new List<string> { "stale" };
        Permissions.Buildings = false;
        TrackBuildSync.BuildingTracks = true;
        TrackBuildSync.FlattenUndoStore.Add(777, new[] { 4, 5, 6 });

        bool escaped = false;
        try
        {
            reset.Invoke(null, null);
        }
        catch (Exception)
        {
            escaped = true;
        }
        Check("RESET: ResetStaticSessionState completes", !escaped);
        Check("RESET: join-gate buffer cleared", joinBuffer.Count == 0);
        Check("RESET: Permissions reset to defaults", Permissions.Buildings);
        Check("RESET: TrackBuildSync state reset", !TrackBuildSync.BuildingTracks);
        Check("RESET: flatten undo cleared", TrackBuildSync.FlattenUndoStore.Take(777) == null);
    }
}
