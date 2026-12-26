using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Cities;
using VoxelTycoon.Deposits;
using VoxelTycoon.Researches;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace PatchTest;

// Independent retest of the v206 -> main economic audit delta (E-01..E-10, H-1..H-13).
// Fresh checks, not copies of the fix authors' assertions: adversarial/edge cases around
// completed-vs-partial migration, coop progress postfix + client getters, loan invariant +
// MoneySync, journal t/p header (incl. recorded 0) and host-local replay under changed
// inflation, E-09 hidden with non-zero Area, E-10 no mutation, H-4/H-5 fail-closed
// behaviour, H-8 nested-collection sanitization and H-10 fingerprint round-trip.
internal static class RetestDeltaTests
{
    private static int _failed;

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags StaticPrivate = BindingFlags.Static | BindingFlags.NonPublic;

    private const string MainGuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string SecondGuid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string ThirdGuid = "cccccccccccccccccccccccccccccccc";

    private static readonly List<(FieldInfo Field, object Previous)> _injected = new();
    private static readonly List<(FieldInfo Field, object Previous)> _staticInjected = new();

    private static void Check(string name, bool ok, string detail = null)
    {
        Console.WriteLine((ok ? "  PASS  " : "  FAIL  ") + name + (detail != null ? " :: " + detail : ""));
        if (!ok) _failed++;
    }

    private static void Guard(string name, Action body)
    {
        try
        {
            body();
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine("  FAIL  " + name + " threw: " + ex);
        }
        finally
        {
            try { CleanupWorld(); } catch (Exception ex) { Console.WriteLine("  cleanup: " + ex.Message); }
        }
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("== INDEPENDENT RETEST v206 -> main delta ==");
        FieldInfo rmField = typeof(LazyManager<ResearchManager>).GetField("_current", BindingFlags.Static | BindingFlags.NonPublic);
        FieldInfo libraryField = typeof(Manager<AssetLibrary>).GetField("<Current>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic);
        object oldRm = rmField?.GetValue(null);
        object oldLibrary = libraryField?.GetValue(null);
        Func<double> oldNow = ContractRegistry.NowProvider;
        try
        {
            Guard("E01_OldBuggySeparateSave_CompletedHealed", E01_OldBuggySeparateSave_CompletedHealed);
            Guard("E01_Split_CompletedAndPartial", E01_Split_CompletedAndPartial);
            Guard("E01_Merge_BestProgress_RoundTrip", E01_Merge_BestProgress_RoundTrip);
            Guard("H1_CompleteDayPostfix_Host", H1_CompleteDayPostfix_Host);
            Guard("H1_ClientGetters_CoopFallback", H1_ClientGetters_CoopFallback);
            Guard("E02_OverRepay_And_MoneySync", E02_OverRepay_And_MoneySync);
            Guard("E03E04_HostLocalJournal_TimePrice_Replay", E03E04_HostLocalJournal_TimePrice_Replay);
            Guard("E03E04_HostLocalLoan_SpoofedCompanyId", E03E04_HostLocalLoan_SpoofedCompanyId);
            Guard("E09_HiddenWithArea_Rejected_VisibleAllowed", E09_HiddenWithArea_Rejected_VisibleAllowed);
            Guard("E10_ResearchIdZero_Host_NoMutation", E10_ResearchIdZero_Host_NoMutation);
            Guard("H8_NullNestedCollections", H8_NullNestedCollections);
            Guard("H8_NextIdExhausted_FailClosed", H8_NextIdExhausted_FailClosed);
            Guard("H10_Fingerprint_Expiry_RoundTrip", H10_Fingerprint_Expiry_RoundTrip);
            Guard("H3_PenaltyWithoutPayer_NoReceiverCredit", H3_PenaltyWithoutPayer_NoReceiverCredit);
            Guard("H4_HqUpgrade_ThrowAfterLevelIncrement", H4_HqUpgrade_ThrowAfterLevelIncrement);
            Guard("H5_CityFund_FundThrow_TaintAndRefund", H5_CityFund_FundThrow_TaintAndRefund);
            Guard("SourceGuards_E05_E07_E08_H4_H5", SourceGuards_E05_E07_E08_H4_H5);
            return _failed == 0 ? 0 : 1;
        }
        finally
        {
            ContractRegistry.NowProvider = oldNow;
            try
            {
                CleanupWorld();
                _injected.Clear();
                _staticInjected.Clear();
                CompanyResearch.Clear();
                if (rmField != null) rmField.SetValue(null, oldRm);
                if (libraryField != null) libraryField.SetValue(null, oldLibrary);
            }
            catch (Exception ex)
            {
                Console.WriteLine("final cleanup: " + ex.Message);
            }
            Console.WriteLine(_failed == 0 ? "RETEST-DELTA: ALL OK" : $"RETEST-DELTA: {_failed} FAILED");
        }
    }

    // ===================== reflection / injection helpers =====================

    private static FieldInfo Field(Type type, string name)
    {
        var field = type.GetField(name, Any);
        if (field == null) throw new InvalidOperationException($"field {type.Name}.{name} not found");
        return field;
    }

    private static void EmitConvert(ILGenerator il, Type type)
    {
        if (type.IsValueType) il.Emit(OpCodes.Unbox_Any, type);
        else il.Emit(OpCodes.Castclass, type);
    }

    private static void SetInstance(FieldInfo field, object target, object value)
    {
        var dm = new DynamicMethod("RetestSetInstance", typeof(void),
            new[] { typeof(object), typeof(object) }, typeof(RetestDeltaTests).Module, skipVisibility: true);
        var il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, field.DeclaringType);
        il.Emit(OpCodes.Ldarg_1);
        EmitConvert(il, field.FieldType);
        il.Emit(OpCodes.Stfld, field);
        il.Emit(OpCodes.Ret);
        ((Action<object, object>)dm.CreateDelegate(typeof(Action<object, object>)))(target, value);
    }

    private static void SetStaticField(FieldInfo field, object value)
    {
        var dm = new DynamicMethod("RetestSetStatic", typeof(void),
            new[] { typeof(object) }, typeof(RetestDeltaTests).Module, skipVisibility: true);
        var il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        if (field.FieldType.IsValueType) il.Emit(OpCodes.Unbox_Any, field.FieldType);
        else il.Emit(OpCodes.Castclass, field.FieldType);
        il.Emit(OpCodes.Stsfld, field);
        il.Emit(OpCodes.Ret);
        ((Action<object>)dm.CreateDelegate(typeof(Action<object>)))(value);
    }

    private static void InjectStatic(FieldInfo field, object value)
    {
        _staticInjected.Add((field, field.GetValue(null)));
        SetStaticField(field, value);
    }

    private static void RestoreInjected()
    {
        for (int i = _staticInjected.Count - 1; i >= 0; i--)
            SetStaticField(_staticInjected[i].Field, _staticInjected[i].Previous);
        _staticInjected.Clear();
    }

    private static void SetCachedPtr(object target, IntPtr pointer)
    {
        var field = typeof(UnityEngine.Object).GetField("m_CachedPtr", BindingFlags.Instance | BindingFlags.NonPublic);
        var dm = new DynamicMethod("RetestSetCachedPtr", typeof(void),
            new[] { typeof(UnityEngine.Object), typeof(IntPtr) }, typeof(RetestDeltaTests).Module, skipVisibility: true);
        var il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, field);
        il.Emit(OpCodes.Ret);
        ((Action<UnityEngine.Object, IntPtr>)dm.CreateDelegate(typeof(Action<UnityEngine.Object, IntPtr>)))((UnityEngine.Object)target, pointer);
    }

    private static object InvokeStatic(Type type, string method, params object[] args)
    {
        var info = type.GetMethod(method, StaticPrivate);
        if (info == null) throw new InvalidOperationException($"static method {type.Name}.{method} not found");
        return info.Invoke(null, args);
    }

    private static void CleanupWorld()
    {
        RestoreInjected();
        CompanyRegistry.LoadFrom(new List<CompanyRecord>(), new List<PlayerBinding>(), "coop");
        ContractRegistry.ResetForTest();
        ContractRegistry.NowProvider = null;
        DepositClaims.Clear();
        CompanyRegions.Clear();
        MutationJournal.Reset();
        MpTaint.Reset();
        MpOpContext.EndOp();
        ModEntry.ReplayingJournal = false;
        ModEntry.Net = null;
        SharedState.Set("VTMP.IsHost", false);
        SharedState.Set("VTMP.IsActive", false);
        CompanyResearch.Clear();
        EconomyIntents.Applying = false;
        ResearchManager_Complete_Patch.Applying = false;
    }

    private sealed class NetEnv : IDisposable
    {
        private readonly NetSession _savedNet;
        private readonly bool _savedHost;
        private readonly bool _savedActive;

        public NetEnv(bool host, bool active)
        {
            _savedNet = ModEntry.Net;
            _savedHost = SharedState.Get<bool>("VTMP.IsHost");
            _savedActive = SharedState.Get<bool>("VTMP.IsActive");
            ModEntry.Net = new NetSession();
            Set(host, active);
        }

        public void Set(bool host, bool active)
        {
            SharedState.Set("VTMP.IsHost", host);
            SharedState.Set("VTMP.IsActive", active);
        }

        public void Dispose()
        {
            ModEntry.Net = _savedNet;
            SharedState.Set("VTMP.IsHost", _savedHost);
            SharedState.Set("VTMP.IsActive", _savedActive);
        }
    }

    private static Dictionary<string, Company> InstallMoneyWorld(double inflation, params (byte Id, string Guid, double Money)[] companies)
    {
        var records = new List<CompanyRecord>();
        var byId = new Dictionary<byte, Company>();
        var byGuid = new Dictionary<string, Company>();
        Company main = null;
        bool first = true;
        foreach (var c in companies)
        {
            records.Add(new CompanyRecord { Guid = c.Guid, CompanyId = c.Id, Name = c.Guid, IsMain = first });
            var company = new Company { Id = c.Id };
            if (c.Money != 0.0) company.AddMoney(c.Money, BudgetItem.Other, false);
            byId[c.Id] = company;
            byGuid[c.Guid] = company;
            if (first) { main = company; first = false; }
        }
        CompanyRegistry.LoadFrom(records, new List<PlayerBinding>(), "separate");
        var manager = (CompanyManager)RuntimeHelpers.GetUninitializedObject(typeof(CompanyManager));
        SetInstance(Field(typeof(CompanyManager), "_idToCompany"), manager, byId);
        SetInstance(Field(typeof(CompanyManager), "<CurrentCompany>k__BackingField"), manager, main);
        InjectStatic(Field(typeof(Manager<CompanyManager>), "<Current>k__BackingField"), manager);
        var inflationManager = (InflationManager)RuntimeHelpers.GetUninitializedObject(typeof(InflationManager));
        SetInstance(Field(typeof(InflationManager), "<ExpensesInflation>k__BackingField"), inflationManager, inflation);
        SetInstance(Field(typeof(InflationManager), "<IncomeInflation>k__BackingField"), inflationManager, inflation);
        InjectStatic(Field(typeof(LazyManager<InflationManager>), "_current"), inflationManager);
        return byGuid;
    }

    // ===================== research state helpers =====================

    private sealed class ResearchSpec
    {
        public int Id;
        public int Days;
        public bool Completed;
        public int CompletedDays;
    }

    private static Research MakeResearch(int assetId, int days)
    {
        var research = (Research)RuntimeHelpers.GetUninitializedObject(typeof(Research));
        research.AssetId = assetId;
        SetInstance(Field(typeof(Research), "<Days>k__BackingField"), research, days);
        return research;
    }

    private static ResearchManager MakeResearchManager(IReadOnlyList<ResearchSpec> specs, out Dictionary<int, Research> byId)
    {
        var rm = (ResearchManager)RuntimeHelpers.GetUninitializedObject(typeof(ResearchManager));
        var researches = new List<Research>();
        byId = new Dictionary<int, Research>();
        Type stateType = typeof(ResearchManager).GetNestedType("ResearchState", BindingFlags.NonPublic);
        Type statesType = typeof(LazyDictionary<,>).MakeGenericType(typeof(Research), stateType);
        object states = Activator.CreateInstance(statesType);
        PropertyInfo indexer = statesType.GetProperty("Item", InstanceAny);
        PropertyInfo completedProperty = stateType.GetProperty("Completed", InstanceAny);
        PropertyInfo daysProperty = stateType.GetProperty("CompletedDays", InstanceAny);
        foreach (ResearchSpec spec in specs)
        {
            Research research = MakeResearch(spec.Id, spec.Days);
            researches.Add(research);
            byId[spec.Id] = research;
            object state = Activator.CreateInstance(stateType, true);
            completedProperty.SetValue(state, spec.Completed, null);
            daysProperty.SetValue(state, spec.CompletedDays, null);
            indexer.SetValue(states, state, new object[] { research });
        }
        Field(typeof(ResearchManager), "_researches").SetValue(rm, researches);
        Field(typeof(ResearchManager), "_states").SetValue(rm, states);
        return rm;
    }

    private static AssetLibrary MakeAssetLibrary(IEnumerable<Research> researches)
    {
        var library = (AssetLibrary)RuntimeHelpers.GetUninitializedObject(typeof(AssetLibrary));
        var assets = new Dictionary<int, object>();
        foreach (Research research in researches) assets[research.AssetId] = research;
        Field(typeof(AssetLibrary), "_assets").SetValue(library, assets);
        return library;
    }

    private static void InstallResearch(ResearchManager rm, AssetLibrary library = null)
    {
        SetStaticField(typeof(LazyManager<ResearchManager>).GetField("_current", BindingFlags.Static | BindingFlags.NonPublic), rm);
        if (library != null)
            SetStaticField(typeof(Manager<AssetLibrary>).GetField("<Current>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic), library);
    }

    private static CompanyRecord CompanyRecordOf(string guid, byte id, bool isMain = false)
    {
        return new CompanyRecord { Guid = guid, CompanyId = id, Name = guid, IsMain = isMain };
    }

    private static void SetResearchMode(params CompanyRecord[] records)
    {
        CompanyRegistry.LoadFrom(new List<CompanyRecord>(records), new List<PlayerBinding>(), "coop");
    }

    private static void SetResearchModeSeparate(params CompanyRecord[] records)
    {
        CompanyRegistry.LoadFrom(new List<CompanyRecord>(records), new List<PlayerBinding>(), "separate");
    }

    private static bool InvokeRemaining(ResearchManager rm, Research research, UniqueList<Lab> labs, out int remaining)
    {
        object[] args = { rm, research, 0, labs };
        bool original = (bool)typeof(ResearchManager_GetRemainingDays_Patch).GetMethod("Prefix", StaticPrivate).Invoke(null, args);
        remaining = (int)args[2];
        return original;
    }

    private static bool InvokeDays(ResearchManager rm, Research research, out int days)
    {
        object[] args = { rm, research, 0 };
        bool original = (bool)typeof(ResearchManager_GetCompletedDays_Patch).GetMethod("Prefix", StaticPrivate).Invoke(null, args);
        days = (int)args[2];
        return original;
    }

    private static bool InvokeProgress(ResearchManager rm, Research research, out float progress)
    {
        object[] args = { rm, research, 0f };
        bool original = (bool)typeof(ResearchManager_GetProgress_Patch).GetMethod("Prefix", StaticPrivate).Invoke(null, args);
        progress = (float)args[2];
        return original;
    }

    // ===================== E-01 =====================

    private static void E01_OldBuggySeparateSave_CompletedHealed()
    {
        CompanyResearch.Clear();
        ResearchManager rm = MakeResearchManager(new[]
        {
            new ResearchSpec { Id = 77, Days = 7, Completed = true, CompletedDays = 0 },
            new ResearchSpec { Id = 78, Days = 7, Completed = false, CompletedDays = 3 },
            new ResearchSpec { Id = 79, Days = 4, Completed = false, CompletedDays = 0 },
        }, out Dictionary<int, Research> byId);
        InstallResearch(rm);
        SetResearchModeSeparate(CompanyRecordOf("A", 1, true));

        // Old v206 split save: Completed got seeded, Progress stayed empty.
        CompanyResearch.LoadFrom(new Dictionary<string, List<int>> { { "A", new List<int> { 77 } } },
            null, new Dictionary<string, Dictionary<int, int>>());

        bool orig77 = InvokeRemaining(rm, byId[77], new UniqueList<Lab>(), out int remaining77);
        bool daysOrig77 = InvokeDays(rm, byId[77], out int days77);
        bool progOrig77 = InvokeProgress(rm, byId[77], out float prog77);
        Check("E-01 old save: completed with empty Progress => remaining 0 (was Days)",
            !orig77 && remaining77 == 0, $"original={orig77} remaining={remaining77}");
        Check("E-01 old save: completed with empty Progress => GetCompletedDays=Days",
            !daysOrig77 && days77 == 7, $"original={daysOrig77} days={days77}");
        Check("E-01 old save: completed with empty Progress => GetProgress=1",
            !progOrig77 && Math.Abs(prog77 - 1f) < 1e-5f, $"original={progOrig77} progress={prog77}");
        // Partial research from the same old save is NOT healed by getters (Progress never seeded):
        // document the residual honestly.
        InvokeRemaining(rm, byId[78], new UniqueList<Lab>(), out int remaining78);
        Check("E-01 old save residual: partial 3/7 lost in Progress => remaining 7 (documented, not healed)",
            remaining78 == 7, $"remaining={remaining78}");
        InvokeRemaining(rm, byId[79], new UniqueList<Lab>(), out int remaining79);
        Check("E-01 old save: untouched research remains Days", remaining79 == 4, $"remaining={remaining79}");
    }

    private static void E01_Split_CompletedAndPartial()
    {
        CompanyResearch.Clear();
        ResearchManager rm = MakeResearchManager(new[]
        {
            new ResearchSpec { Id = 101, Days = 7, Completed = true, CompletedDays = 7 },
            new ResearchSpec { Id = 102, Days = 5, Completed = true, CompletedDays = 0 },
            new ResearchSpec { Id = 103, Days = 6, Completed = false, CompletedDays = 2 },
            new ResearchSpec { Id = 104, Days = 4, Completed = false, CompletedDays = 0 },
            new ResearchSpec { Id = 105, Days = 3, Completed = false, CompletedDays = 9 },
        }, out Dictionary<int, Research> byId);
        InstallResearch(rm);
        SetResearchMode(CompanyRecordOf("A", 1, true), CompanyRecordOf("B", 2));
        CompanyResearch.SeedFromGlobalOnSeparation();
        SetResearchModeSeparate(CompanyRecordOf("A", 1, true), CompanyRecordOf("B", 2));

        foreach (string c in new[] { "A", "B" })
        {
            Check($"E-01 split {c}: completed 101 => Progress=Days (7)", CompanyResearch.IsCompleted(c, 101) && CompanyResearch.GetProgressDays(c, 101) == 7,
                $"c={CompanyResearch.IsCompleted(c, 101)} p={CompanyResearch.GetProgressDays(c, 101)}");
            Check($"E-01 split {c}: completed w/o CompletedDays 102 => Progress=Days (5)", CompanyResearch.IsCompleted(c, 102) && CompanyResearch.GetProgressDays(c, 102) == 5,
                $"c={CompanyResearch.IsCompleted(c, 102)} p={CompanyResearch.GetProgressDays(c, 102)}");
            Check($"E-01 split {c}: partial 103 => Progress=2, not completed", !CompanyResearch.IsCompleted(c, 103) && CompanyResearch.GetProgressDays(c, 103) == 2,
                $"c={CompanyResearch.IsCompleted(c, 103)} p={CompanyResearch.GetProgressDays(c, 103)}");
            Check($"E-01 split {c}: untouched 104 => Progress=0", CompanyResearch.GetProgressDays(c, 104) == 0,
                $"p={CompanyResearch.GetProgressDays(c, 104)}");
            Check($"E-01 split {c}: partial 105 (>Days 9) clamped to 3", CompanyResearch.GetProgressDays(c, 105) == 3,
                $"p={CompanyResearch.GetProgressDays(c, 105)}");
        }
        // own separate progress must survive a second seed
        CompanyResearch.IncrementProgress("A", 103);
        CompanyResearch.SeedCompany("A");
        Check("E-01 split: re-seed keeps own separate progress (A/103=3, B/103=2)",
            CompanyResearch.GetProgressDays("A", 103) == 3 && CompanyResearch.GetProgressDays("B", 103) == 2,
            $"A={CompanyResearch.GetProgressDays("A", 103)} B={CompanyResearch.GetProgressDays("B", 103)}");
        // separate getters on B's partial state
        // NOTE: without a scoped owner the getter resolves MainRecord (~ company A), whose
        // 103 progress is 3 after the IncrementProgress above => Days 6 - 3 = 3.
        InvokeRemaining(rm, byId[103], new UniqueList<Lab>(), out int remaining103);
        Check("E-01 split: separate getter partial 103 (main A: 3/6) => remaining 3", remaining103 == 3, $"remaining={remaining103}");
    }

    private static void E01_Merge_BestProgress_RoundTrip()
    {
        CompanyResearch.Clear();
        ResearchManager rm = MakeResearchManager(new[]
        {
            new ResearchSpec { Id = 301, Days = 7, Completed = true, CompletedDays = 0 },
            new ResearchSpec { Id = 302, Days = 5, Completed = false, CompletedDays = 0 },
            new ResearchSpec { Id = 303, Days = 6, Completed = false, CompletedDays = 1 },
            new ResearchSpec { Id = 304, Days = 3, Completed = true, CompletedDays = 0 },
            new ResearchSpec { Id = 305, Days = 4, Completed = false, CompletedDays = 0 },
        }, out Dictionary<int, Research> byId);
        AssetLibrary library = MakeAssetLibrary(byId.Values);
        InstallResearch(rm, library);
        SetResearchModeSeparate(CompanyRecordOf("A", 1, true), CompanyRecordOf("B", 2));
        CompanyResearch.LoadFrom(
            new Dictionary<string, List<int>> { { "A", new List<int> { 301, 304 } }, { "B", new List<int>() } },
            null,
            new Dictionary<string, Dictionary<int, int>>
            {
                { "A", new Dictionary<int, int> { { 301, 7 }, { 302, 3 }, { 303, 4 }, { 304, 0 } } },
                { "B", new Dictionary<int, int> { { 301, 2 }, { 302, 1 }, { 303, 2 }, { 304, 1 } } },
            });
        string error = (string)typeof(ModeMigration).GetMethod("MergeResearch", StaticPrivate).Invoke(null, null);
        Check("E-01 merge: MergeResearch returns null", error == null, error ?? "<null>");
        Check("E-01 merge: completed 301 => vanilla CompletedDays=7", rm.GetCompletedDays(byId[301]) == 7, $"days={rm.GetCompletedDays(byId[301])}");
        Check("E-01 merge: completed 304 with Progress 0/1 => vanilla CompletedDays=Days=3", rm.GetCompletedDays(byId[304]) == 3, $"days={rm.GetCompletedDays(byId[304])}");
        Check("E-01 merge: partial 302 => bestProgress 3", rm.GetCompletedDays(byId[302]) == 3 && !rm.IsCompleted(byId[302]), $"days={rm.GetCompletedDays(byId[302])}");
        Check("E-01 merge: partial 303 => bestProgress 4 (no regression to base 1)", rm.GetCompletedDays(byId[303]) == 4 && !rm.IsCompleted(byId[303]), $"days={rm.GetCompletedDays(byId[303])}");
        Check("E-01 merge: untouched 305 => 0", rm.GetCompletedDays(byId[305]) == 0, $"days={rm.GetCompletedDays(byId[305])}");
        var snap = CompanyResearch.Snapshot();
        Check("E-01 merge: __coop_main__ = completed union only (301,304), not partials",
            snap.TryGetValue(CompanyResearch.CoopMainKey, out List<int> coopIds)
            && coopIds.Contains(301) && coopIds.Contains(304) && !coopIds.Contains(302) && !coopIds.Contains(303),
            coopIds == null ? "<none>" : string.Join(",", coopIds));
        // next split must re-seed from the normalized vanilla state
        SetResearchMode(CompanyRecordOf("A", 1, true), CompanyRecordOf("B", 2));
        CompanyResearch.SeedFromGlobalOnSeparation();
        SetResearchModeSeparate(CompanyRecordOf("A", 1, true), CompanyRecordOf("B", 2));
        Check("E-01 round-trip split: A gets 301={completed,7}, 304={completed,3}, 302=3, 303=4, 305=0",
            CompanyResearch.IsCompleted("A", 301) && CompanyResearch.GetProgressDays("A", 301) == 7
            && CompanyResearch.IsCompleted("A", 304) && CompanyResearch.GetProgressDays("A", 304) == 3
            && !CompanyResearch.IsCompleted("A", 302) && CompanyResearch.GetProgressDays("A", 302) == 3
            && !CompanyResearch.IsCompleted("A", 303) && CompanyResearch.GetProgressDays("A", 303) == 4
            && CompanyResearch.GetProgressDays("A", 305) == 0,
            $"301={CompanyResearch.GetProgressDays("A", 301)}/c={CompanyResearch.IsCompleted("A", 301)} 304={CompanyResearch.GetProgressDays("A", 304)}/c={CompanyResearch.IsCompleted("A", 304)} "
            + $"302={CompanyResearch.GetProgressDays("A", 302)} 303={CompanyResearch.GetProgressDays("A", 303)} 305={CompanyResearch.GetProgressDays("A", 305)}");
        InvokeRemaining(rm, byId[301], new UniqueList<Lab>(), out int remaining301);
        InvokeRemaining(rm, byId[303], new UniqueList<Lab>(), out int remaining303);
        Check("E-01 round-trip: separate getters remaining 301=0, 303=2", remaining301 == 0 && remaining303 == 2,
            $"301={remaining301} 303={remaining303}");
    }

    // ===================== H-1 =====================

    private static void H1_CompleteDayPostfix_Host()
    {
        CompanyResearch.Clear();
        ResearchManager rm = MakeResearchManager(new[]
        {
            new ResearchSpec { Id = 501, Days = 5, Completed = false, CompletedDays = 2 },
            new ResearchSpec { Id = 502, Days = 4, Completed = false, CompletedDays = 0 },
        }, out Dictionary<int, Research> byId);
        InstallResearch(rm);
        SetResearchMode(CompanyRecordOf("A", 1, true));
        using var net = new NetEnv(host: true, active: true);
        MethodInfo postfix = typeof(ResearchManager_CompleteDay_Patch).GetMethod("Postfix", StaticPrivate);
        Check("H-1 postfix exists", postfix != null);
        if (postfix == null) return;

        postfix.Invoke(null, new object[] { rm, byId[501] });
        Check("H-1 postfix: coop first day with vanilla CompletedDays=2 => __coop_main__=2",
            CompanyResearch.GetProgressDays(CompanyResearch.CoopMainKey, 501) == 2,
            $"progress={CompanyResearch.GetProgressDays(CompanyResearch.CoopMainKey, 501)}");

        // simulate vanilla CompleteDay increment 2 -> 3
        object states = Field(typeof(ResearchManager), "_states").GetValue(rm);
        object state501 = states.GetType().GetProperty("Item", InstanceAny).GetValue(states, new object[] { byId[501] });
        state501.GetType().GetProperty("CompletedDays", InstanceAny).SetValue(state501, 3);
        postfix.Invoke(null, new object[] { rm, byId[501] });
        Check("H-1 postfix: next day (vanilla 3, coop was 2) => __coop_main__=3",
            CompanyResearch.GetProgressDays(CompanyResearch.CoopMainKey, 501) == 3,
            $"progress={CompanyResearch.GetProgressDays(CompanyResearch.CoopMainKey, 501)}");

        state501.GetType().GetProperty("Completed", InstanceAny).SetValue(state501, true);
        postfix.Invoke(null, new object[] { rm, byId[501] });
        Check("H-1 postfix: completed => __coop_main__=Days (5)",
            CompanyResearch.GetProgressDays(CompanyResearch.CoopMainKey, 501) == 5,
            $"progress={CompanyResearch.GetProgressDays(CompanyResearch.CoopMainKey, 501)}");

        postfix.Invoke(null, new object[] { rm, byId[502] });
        Check("H-1 postfix: day-zero research (vanilla 0) writes nothing", CompanyResearch.GetProgressDays(CompanyResearch.CoopMainKey, 502) == 0,
            $"progress={CompanyResearch.GetProgressDays(CompanyResearch.CoopMainKey, 502)}");

        // separate era: postfix must be a no-op (separate progress is tracked by CompleteDayForCompany)
        SetResearchModeSeparate(CompanyRecordOf("A", 1, true));
        state501.GetType().GetProperty("CompletedDays", InstanceAny).SetValue(state501, 4);
        postfix.Invoke(null, new object[] { rm, byId[501] });
        Check("H-1 postfix: no-op in separate mode", CompanyResearch.GetProgressDays(CompanyResearch.CoopMainKey, 501) == 5,
            $"progress={CompanyResearch.GetProgressDays(CompanyResearch.CoopMainKey, 501)}");
    }

    private static void H1_ClientGetters_CoopFallback()
    {
        CompanyResearch.Clear();
        ResearchManager rm = MakeResearchManager(new[]
        {
            new ResearchSpec { Id = 601, Days = 5, Completed = false, CompletedDays = 0 },
            new ResearchSpec { Id = 602, Days = 4, Completed = false, CompletedDays = 0 },
            new ResearchSpec { Id = 603, Days = 6, Completed = true, CompletedDays = 0 },
        }, out Dictionary<int, Research> byId);
        InstallResearch(rm);
        SetResearchMode(CompanyRecordOf("A", 1, true));
        CompanyResearch.LoadFrom(new Dictionary<string, List<int>>(),
            null, new Dictionary<string, Dictionary<int, int>>
            {
                { CompanyResearch.CoopMainKey, new Dictionary<int, int> { { 601, 3 }, { 602, 9 } } },
            });
        using var net = new NetEnv(host: false, active: true);

        bool orig601 = InvokeRemaining(rm, byId[601], new UniqueList<Lab>(), out int remaining601);
        bool origDays601 = InvokeDays(rm, byId[601], out int days601);
        bool origProg601 = InvokeProgress(rm, byId[601], out float prog601);
        Check("H-1 client coop getter: 601 partial coop=3/5 => remaining 2", !orig601 && remaining601 == 2, $"original={orig601} remaining={remaining601}");
        Check("H-1 client coop getter: 601 => GetCompletedDays=3", !origDays601 && days601 == 3, $"original={origDays601} days={days601}");
        Check("H-1 client coop getter: 601 => GetProgress=0.6", !origProg601 && Math.Abs(prog601 - 0.6f) < 1e-5f, $"original={origProg601} progress={prog601}");

        bool origDays602 = InvokeDays(rm, byId[602], out int days602);
        InvokeRemaining(rm, byId[602], new UniqueList<Lab>(), out int remaining602);
        Check("H-1 client coop getter: coop progress > Days clamped (602 => days 4, remaining 0)",
            !origDays602 && days602 == 4 && remaining602 == 0, $"days={days602} remaining={remaining602}");

        bool origDays603 = InvokeDays(rm, byId[603], out int days603);
        InvokeRemaining(rm, byId[603], new UniqueList<Lab>(), out int remaining603);
        InvokeProgress(rm, byId[603], out float prog603);
        Check("H-1 client coop getter: completed with CompletedDays=0 => days=6, remaining 0, progress 1",
            !origDays603 && days603 == 6 && remaining603 == 0 && Math.Abs(prog603 - 1f) < 1e-5f,
            $"orig={origDays603} days={days603} remaining={remaining603} progress={prog603}");

        // host must NOT use the client coop fallback (vanilla stays authoritative)
        net.Set(host: true, active: true);
        bool hostOrig = InvokeRemaining(rm, byId[601], new UniqueList<Lab>(), out _);
        bool hostDaysOrig = InvokeDays(rm, byId[601], out _);
        Check("H-1 host: coop fallback not applied (original getters run)", hostOrig && hostDaysOrig,
            $"remainingOrig={hostOrig} daysOrig={hostDaysOrig}");

        // no net (solo/offline): fallback not applied either
        ModEntry.Net = null;
        bool soloOrig = InvokeRemaining(rm, byId[601], new UniqueList<Lab>(), out _);
        Check("H-1 solo: coop fallback not applied", soloOrig, $"original={soloOrig}");
    }

    // ===================== E-02 =====================

    private static void E02_OverRepay_And_MoneySync()
    {
        using var _ = new NetEnv(host: false, active: true);
        var inflationManager = (InflationManager)RuntimeHelpers.GetUninitializedObject(typeof(InflationManager));
        SetInstance(Field(typeof(InflationManager), "<ExpensesInflation>k__BackingField"), inflationManager, 1.0);
        SetInstance(Field(typeof(InflationManager), "<IncomeInflation>k__BackingField"), inflationManager, 1.0);
        InjectStatic(Field(typeof(LazyManager<InflationManager>), "_current"), inflationManager);
        CompanyRegistry.LoadFrom(new List<CompanyRecord> { CompanyRecordOf(MainGuid, 3, true) }, new List<PlayerBinding>(), "coop");
        var company = new Company { Id = 3 };
        company.AddMoney(50000.0, BudgetItem.Other, false);
        SetInstance(Field(typeof(Company), "<LoanCount>k__BackingField"), company, 1);
        SetInstance(Field(typeof(Company), "<LoanStep>k__BackingField"), company, 25000.0);
        SetInstance(Field(typeof(Company), "_maxLoanCount"), company, 10);
        var manager = (CompanyManager)RuntimeHelpers.GetUninitializedObject(typeof(CompanyManager));
        SetInstance(Field(typeof(CompanyManager), "_idToCompany"), manager, new Dictionary<byte, Company> { { 3, company } });
        InjectStatic(Field(typeof(Manager<CompanyManager>), "<Current>k__BackingField"), manager);

        (bool rejected, string reason) ApplyLoan(bool borrow, int count, byte companyId)
        {
            MpOpContext.BeginApply();
            try
            {
                var msg = new NetMessage { Type = MsgType.LoanIntent, BuildPrice = borrow ? 1.0 : 0.0, ResearchId = count, CompanyId = companyId };
                InvokeStatic(typeof(ModEntry), "HandleLoanIntent", msg, 0);
                return (MpOpContext.RejectedThisOp, MpOpContext.RejectReason);
            }
            finally
            {
                MpOpContext.EndOp();
            }
        }

        var r = ApplyLoan(borrow: false, count: 1, 3);
        Check("E-02: first Repay(1) from LoanCount=1 passes => LoanCount=0, Money=25000",
            !r.rejected && company.LoanCount == 0 && Math.Abs(company.Money - 25000.0) < 1e-6,
            $"rejected={r.rejected}/{r.reason} loan={company.LoanCount} money={company.Money}");

        r = ApplyLoan(borrow: false, count: 1, 3);
        Check("E-02: double-click second Repay(1) from 0 => Reject loan_limit_reached, LoanCount stays 0, Money stays 25000",
            r.rejected && r.reason == "loan_limit_reached" && company.LoanCount == 0 && Math.Abs(company.Money - 25000.0) < 1e-6,
            $"rejected={r.rejected}/{r.reason} loan={company.LoanCount} money={company.Money}");

        // Borrow past Max must be rejected without int overflow; borrow exactly up to Max works.
        r = ApplyLoan(borrow: true, count: int.MaxValue, 3);
        Check("E-02: Borrow(int.MaxValue) rejected, state unchanged, no overflow",
            r.rejected && company.LoanCount == 0 && Math.Abs(company.Money - 25000.0) < 1e-6,
            $"rejected={r.rejected}/{r.reason} loan={company.LoanCount} money={company.Money}");
        r = ApplyLoan(borrow: true, count: 10, 3);
        Check("E-02: Borrow(10) from 0/Max=10 passes => LoanCount=10, Money=275000",
            !r.rejected && company.LoanCount == 10 && Math.Abs(company.Money - 275000.0) < 1e-6,
            $"rejected={r.rejected}/{r.reason} loan={company.LoanCount} money={company.Money}");
        r = ApplyLoan(borrow: true, count: 1, 3);
        Check("E-02: Borrow(1) at max rejected", r.rejected && r.reason == "loan_limit_reached" && company.LoanCount == 10,
            $"rejected={r.rejected}/{r.reason} loan={company.LoanCount}");

        // Over-repay after a corrupt negative counter is refused; borrow from -1 heals to 0 (1:1 refund).
        SetInstance(Field(typeof(Company), "<LoanCount>k__BackingField"), company, -1);
        SetInstance(Field(typeof(Company), "<Money>k__BackingField"), company, 50000.0);
        r = ApplyLoan(borrow: false, count: 1, 3);
        Check("E-02: Repay from corrupted LoanCount=-1 refused", r.rejected && company.LoanCount == -1, $"rejected={r.rejected}/{r.reason} loan={company.LoanCount}");
        r = ApplyLoan(borrow: true, count: 1, 3);
        Check("E-02: Borrow(1) from -1 heals debt to 0 and moves exactly one step",
            !r.rejected && company.LoanCount == 0 && Math.Abs(company.Money - 75000.0) < 1e-6,
            $"rejected={r.rejected}/{r.reason} loan={company.LoanCount} money={company.Money}");

        // MoneySync must apply a negative host LoanCount (heals divergence) and money together.
        SetInstance(Field(typeof(Company), "<LoanCount>k__BackingField"), company, 3);
        var msg = new NetMessage { Type = MsgType.MoneySync, CompanyId = 3, LoanCount = -1, Money = 5000.0 };
        var handler = typeof(ModEntry).GetMethod("HandleCase_MoneySync", BindingFlags.Instance | BindingFlags.NonPublic);
        var modInstance = (ModEntry)RuntimeHelpers.GetUninitializedObject(typeof(ModEntry));
        handler.Invoke(modInstance, new object[] { msg, 0 });
        Check("E-02: MoneySync(LoanCount=-1) applied on client (no stuck old count)",
            company.LoanCount == -1 && Math.Abs(company.Money - 5000.0) < 1e-6,
            $"loan={company.LoanCount} money={company.Money}");
    }

    // ===================== E-03 / E-04 =====================

    private static bool Replay(OpJournal.ReplayEntry entry, Action<NetMessage> handler)
    {
        var msg = MpJson.Deserialize<NetMessage>(entry.Json);
        if (msg == null) return false;
        ModEntry.ReplayingJournal = true;
        MpOpContext.BeginReplay(msg, entry);
        try
        {
            handler(msg);
            return !MpOpContext.RejectedThisOp && !MpOpContext.PartialApply;
        }
        finally
        {
            MpOpContext.EndOp();
            ModEntry.ReplayingJournal = false;
        }
    }

    private static bool HeaderOk(OpJournal.ReplayEntry entry, long seq)
    {
        return entry != null && entry.Seq == seq && entry.HasHeader && entry.HostLocal
            && entry.ActorPlayerId == 0 && entry.ActorCompanyGuid == MainGuid && entry.Nonce == "";
    }

    private static void E03E04_HostLocalJournal_TimePrice_Replay()
    {
        const int item = 7;
        using var probe = new JournalProbe();
        using var net = new NetEnv(host: true, active: true);
        var world = InstallMoneyWorld(1.0, (1, MainGuid, 1000000.0), (2, SecondGuid, 0.0));
        var main = world[MainGuid];
        var customer = world[SecondGuid];
        double clock = 100.0;
        ContractRegistry.ResetForTest();
        ContractRegistry.NowProvider = () => clock;
        ContractRegistry.OnDelivery(MainGuid, SecondGuid, item, 2.0, 1f);

        long seq0 = OperationStreams.WorldSeq;
        ContractSync.Request(ContractSync.ActionSign, 0, item, SecondGuid);
        var entries = probe.Flush();
        Check("E-04: host-local contract sign writes one entry with HostLocal header (seq=+1)",
            entries.Count == 1 && HeaderOk(entries[0], seq0 + 1), $"count={entries.Count} seq={entries.FirstOrDefault()?.Seq}");
        Check("E-03: host-local sign journal header t=100 (live op time), p absent (-1)",
            entries.Count == 1 && Math.Abs(entries[0].TimeDays - 100.0) < 1e-9 && entries[0].Price < 0.0,
            $"t={entries.FirstOrDefault()?.TimeDays} p={entries.FirstOrDefault()?.Price}");
        Check("E-04: host-local sign applied live at t=100 (SignedAt=100, ExpiresAt=160)",
            ContractRegistry.ActiveFor(SecondGuid, item) is { } live && live.SignedAt == 100.0 && live.ExpiresAt == 160.0,
            ContractRegistry.ActiveFor(SecondGuid, item)?.ExpiresAt.ToString() ?? "<none>");

        clock = 120.0;
        var liveContract = ContractRegistry.ActiveFor(SecondGuid, item);
        liveContract.Satisfaction = 70f;
        ContractSync.Request(ContractSync.ActionTerminate, liveContract.Id, 0, null);
        entries = probe.Flush();
        Check("E-04: host-local terminate writes second entry with t=120, p=500000 (penalty recorded pre-mutation)",
            entries.Count == 2 && entries[1].HasHeader && entries[1].HostLocal
            && Math.Abs(entries[1].TimeDays - 120.0) < 1e-9 && Math.Abs(entries[1].Price - 500000.0) < 1e-6,
            $"count={entries.Count} t={entries.ElementAtOrDefault(1)?.TimeDays} p={entries.ElementAtOrDefault(1)?.Price}");
        Check("E-04: live terminate moved penalty main->customer (main=500000, customer=500000)",
            Math.Abs(main.Money - 500000.0) < 1e-6 && Math.Abs(customer.Money - 500000.0) < 1e-6,
            $"main={main.Money} customer={customer.Money}");

        // Replay BOTH entries from a save at t=100 under changed inflation (2.0): recorded t/p
        // must win over the rolled-back state and over re-inflated penalty.
        InstallMoneyWorld(2.0, (1, MainGuid, 1000000.0), (2, SecondGuid, 0.0));
        main = CompanyResolver.Resolve(1);
        customer = CompanyResolver.Resolve(2);
        clock = 100.0;
        ContractRegistry.ResetForTest();
        ContractRegistry.NowProvider = () => clock;
        ContractRegistry.OnDelivery(MainGuid, SecondGuid, item, 2.0, 1f);
        net.Set(host: false, active: false);
        bool signOk = Replay(entries[0], m => ContractSync.ApplyIntent(m));
        var replayed = ContractRegistry.ActiveFor(SecondGuid, item);
        Check("E-03/E-04 replay: sign recreated from recorded t=100 (SignedAt=100, ExpiresAt=160) despite first-right at save time",
            signOk && replayed != null && replayed.SignedAt == 100.0 && replayed.ExpiresAt == 160.0,
            $"ok={signOk} signed={replayed?.SignedAt} expires={replayed?.ExpiresAt}");
        bool termOk = Replay(entries[1], m => ContractSync.ApplyIntent(m));
        var ended = ContractRegistry.Snapshot().Find(c => c.Id == replayed?.Id);
        Check("E-03/E-04 replay: terminate restores EndedAt=120 (recorded t, not save time 100)",
            termOk && ended != null && !ended.Active && ended.EndReason == "manual" && ended.EndedAt == 120.0,
            $"ok={termOk} active={ended?.Active} reason={ended?.EndReason} endedAt={ended?.EndedAt}");
        Check("E-03 replay: penalty uses recorded p=500000, NOT inflation=2.0 => 1000000 (main=500000, customer=500000)",
            Math.Abs(main.Money - 500000.0) < 1e-6 && Math.Abs(customer.Money - 500000.0) < 1e-6,
            $"main={main.Money} customer={customer.Money}");

        // Header round-trip boundary: a recorded 0 must survive as 0 (not treated as absent -1).
        var probe2 = new JournalProbe();
        try
        {
            using var net2 = new NetEnv(host: true, active: true);
            InstallMoneyWorld(1.0, (1, MainGuid, 0.0));
            ContractRegistry.ResetForTest();
            ContractRegistry.NowProvider = () => 0.0;
            MpOpContext.NoteJournalOpPrice(0.0);
            bool appended = HostLocalJournal.Append(new NetMessage { Type = MsgType.LoanIntent, ResearchId = 1, CompanyId = 1 }, "zero-meta");
            var zeroEntries = probe2.Flush();
            Check("E-03: journal header records t=0 and p=0 (distinguishable from missing -1)",
                appended && zeroEntries.Count == 1 && zeroEntries[0].TimeDays == 0.0 && zeroEntries[0].Price == 0.0,
                $"count={zeroEntries.Count} t={zeroEntries.FirstOrDefault()?.TimeDays} p={zeroEntries.FirstOrDefault()?.Price}");
        }
        finally
        {
            probe2.Dispose();
        }
    }

    private static void E03E04_HostLocalLoan_SpoofedCompanyId()
    {
        using var probe = new JournalProbe();
        using var net = new NetEnv(host: true, active: true);
        var world = InstallMoneyWorld(1.0, (1, MainGuid, 0.0), (2, SecondGuid, 0.0));
        var main = world[MainGuid];
        var customer = world[SecondGuid];
        SetInstance(Field(typeof(Company), "<LoanStep>k__BackingField"), main, 25000.0);
        SetInstance(Field(typeof(Company), "_maxLoanCount"), main, 10);
        ContractRegistry.ResetForTest();
        ContractRegistry.NowProvider = () => 100.0;

        // Emulate what Company_Borrow_Patch.Postfix does after the vanilla host-local Borrow(1).
        main.Borrow(1);
        var postfix = typeof(Company_Borrow_Patch).GetMethod("Postfix", StaticPrivate);
        postfix.Invoke(null, new object[] { main, 1 });
        var entries = probe.Flush();
        var msg = entries.Count == 1 ? MpJson.Deserialize<NetMessage>(entries[0].Json) : null;
        Check("E-04: host-local Borrow writes LoanIntent(borrow, 1) entry with HostLocal header and t=100",
            entries.Count == 1 && HeaderOk(entries[0], entries[0].Seq) && entries[0].TimeDays == 100.0
            && msg != null && msg.Type == MsgType.LoanIntent && msg.BuildPrice == 1.0 && msg.ResearchId == 1 && msg.CompanyId == 1,
            $"count={entries.Count} t={entries.FirstOrDefault()?.TimeDays} type={msg?.Type} bid={msg?.BuildPrice} n={msg?.ResearchId} cid={msg?.CompanyId}");
        Check("E-04: live Borrow applied on main only (main loan=1 money=25000, customer untouched)",
            main.LoanCount == 1 && Math.Abs(main.Money - 25000.0) < 1e-6 && customer.LoanCount == 0 && Math.Abs(customer.Money) < 1e-6,
            $"main={main.LoanCount}/{main.Money} customer={customer.LoanCount}/{customer.Money}");

        // Replay from save: tamper payload CompanyId to the other company; the trusted header
        // (MainGuid) must still be the borrower; no new journal entry while replaying.
        InstallMoneyWorld(1.0, (1, MainGuid, 0.0), (2, SecondGuid, 0.0));
        main = CompanyResolver.Resolve(1);
        customer = CompanyResolver.Resolve(2);
        SetInstance(Field(typeof(Company), "<LoanStep>k__BackingField"), main, 25000.0);
        SetInstance(Field(typeof(Company), "_maxLoanCount"), main, 10);
        net.Set(host: false, active: false);
        var tampered = MpJson.Deserialize<NetMessage>(entries[0].Json);
        tampered.CompanyId = 2;
        ModEntry.ReplayingJournal = true;
        MpOpContext.BeginReplay(tampered, entries[0]);
        try
        {
            InvokeStatic(typeof(ModEntry), "HandleLoanIntent", tampered, 0);
            Check("E-04 replay: host-local Borrow reproduces on header actor (main loan=1 money=25000, not spoofed CompanyId)",
                !MpOpContext.RejectedThisOp && !MpOpContext.PartialApply
                && main.LoanCount == 1 && Math.Abs(main.Money - 25000.0) < 1e-6
                && customer.LoanCount == 0 && Math.Abs(customer.Money) < 1e-6,
                $"rejected={MpOpContext.RejectedThisOp}/{MpOpContext.RejectReason} partial={MpOpContext.PartialApply} "
                + $"main={main.LoanCount}/{main.Money} customer={customer.LoanCount}/{customer.Money}");
        }
        finally
        {
            MpOpContext.EndOp();
            ModEntry.ReplayingJournal = false;
        }
        var after = probe.Flush();
        Check("E-04: replay does not append a duplicate journal entry", after.Count == 1, $"count={after.Count}");
    }

    // ===================== E-09 =====================

    private static Region MakeRegion(int id, RegionState state, int areaCount, int tier)
    {
        var region = (Region)RuntimeHelpers.GetUninitializedObject(typeof(Region));
        SetInstance(Field(typeof(Region), "<Id>k__BackingField"), region, id);
        SetInstance(Field(typeof(Region), "<State>k__BackingField"), region, state);
        SetInstance(Field(typeof(Region), "<Tier>k__BackingField"), region, tier);
        SetInstance(Field(typeof(Region), "_cities"), region, new List<City>());
        SetInstance(Field(typeof(Region), "_deposits"), region, new List<Deposit>());
        var area = new HashSet<Xz>();
        for (int i = 0; i < areaCount; i++) area.Add(new Xz(i, 0));
        SetInstance(Field(typeof(Region), "<Area>k__BackingField"), region, area);
        return region;
    }

    private static void InstallRegionManager(params Region[] regions)
    {
        var manager = (RegionManager)RuntimeHelpers.GetUninitializedObject(typeof(RegionManager));
        SetInstance(Field(typeof(RegionManager), "_regions"), manager, new List<Region>(regions));
        InjectStatic(Field(typeof(Manager<RegionManager>), "<Current>k__BackingField"), manager);
    }

    private static RegionState StateOf(Region region) => (RegionState)Field(typeof(Region), "<State>k__BackingField").GetValue(region);

    private static void E09_HiddenWithArea_Rejected_VisibleAllowed()
    {
        // Hidden region that HAS a non-empty Area and a positive price: the guard must be
        // State==Visible, not "price > 0". Attacker has enough money -> still rejected.
        InstallMoneyWorld(1.0, (1, "g", 5000000.0));
        var company = CompanyResolver.Resolve(1);
        var hidden = MakeRegion(900, RegionState.Hidden, areaCount: 100, tier: 3);
        InstallRegionManager(hidden);
        using (var net = new NetEnv(host: true, active: true))
        {
            try
            {
                MpOpContext.BeginApply();
                MutationJournal.Reset();
                MutationJournal.Open();
                double price = hidden.Price;
                Exception escaped = null;
                try
                {
                    EconomyIntents.Handle(new NetMessage { Type = MsgType.RegionUnlockIntent, RegionId = 900, CompanyId = 1 });
                }
                catch (Exception ex) { escaped = ex; }
                Check("E-09: hidden region WITH Area>0 and affordable price still Reject(no_region)", escaped == null
                    && MpOpContext.RejectedThisOp && MpOpContext.RejectReason == "no_region" && price > 0.0,
                    $"escaped={escaped?.GetType().Name} rejected={MpOpContext.RejectedThisOp}/{MpOpContext.RejectReason} price={price}");
                Check("E-09: hidden-with-Area: money untouched, state Hidden, no partial",
                    company != null && Math.Abs(company.Money - 5000000.0) < 1e-6 && StateOf(hidden) == RegionState.Hidden && !MpOpContext.PartialApply,
                    $"money={company?.Money} state={StateOf(hidden)} partial={MpOpContext.PartialApply}");
                Check("E-09: hidden-with-Area ResolveResult(true)==Rejected", MpOpContext.ResolveResult(true) == ApplyResult.Rejected,
                    MpOpContext.ResolveResult(true).ToString());
            }
            finally { MpOpContext.EndOp(); MutationJournal.Close(); }
        }
        CleanupWorld();

        // Visible region with enough money must PASS the state guard and be charged; the fake
        // RegionManager cannot complete UnlockRegion without Unity, so the handler may end
        // partial after the charge — what matters is no no_region reject and money moved.
        InstallMoneyWorld(1.0, (1, "g", 5000000.0));
        company = CompanyResolver.Resolve(1);
        var visible = MakeRegion(901, RegionState.Visible, areaCount: 100, tier: 0);
        InstallRegionManager(MakeRegion(910, RegionState.Unlocked, areaCount: 1, tier: 0), visible);
        using (var net = new NetEnv(host: true, active: true))
        {
            try
            {
                MpOpContext.BeginApply();
                MutationJournal.Reset();
                MutationJournal.Open();
                double price = visible.Price;
                Exception escaped = null;
                try
                {
                    EconomyIntents.Handle(new NetMessage { Type = MsgType.RegionUnlockIntent, RegionId = 901, CompanyId = 1 });
                }
                catch (Exception ex) { escaped = ex; }
                Check("E-09: visible region passes state guard (no no_region, charged price, no escape)",
                    escaped == null && !(MpOpContext.RejectedThisOp && MpOpContext.RejectReason == "no_region")
                    && price > 0.0 && company != null && Math.Abs(company.Money - (5000000.0 - price)) < 1e-6,
                    $"escaped={escaped?.GetType().Name} rejected={MpOpContext.RejectedThisOp}/{MpOpContext.RejectReason} price={price} money={company?.Money}");
            }
            finally { MpOpContext.EndOp(); MutationJournal.Close(); }
        }
    }

    // ===================== E-10 =====================

    private static Lab MakeLab(out BuildingRefDto labRef)
    {
        var lab = (Lab)RuntimeHelpers.GetUninitializedObject(typeof(Lab));
        SetInstance(Field(typeof(Lab), "_itemToRequiredCount"), lab, new Dictionary<Item, int>());
        SetInstance(Field(typeof(Lab), "_research"), lab, new Research());
        SetCachedPtr(lab, (IntPtr)1);

        var shared = (LabSharedData)RuntimeHelpers.GetUninitializedObject(typeof(LabSharedData));
        SetInstance(Field(typeof(BuildingSharedData), "<AssetId>k__BackingField"), shared, 4242);
        SetInstance(Field(typeof(Building), "_sharedData"), lab, shared);
        SetInstance(Field(typeof(Building), "<Position>k__BackingField"), lab, new Xyz(11, 5, 33));
        SetInstance(Field(typeof(Building), "_rotation"), lab, (BuildingRotation)2);

        var manager = (BuildingManager)RuntimeHelpers.GetUninitializedObject(typeof(BuildingManager));
        var buildings = new UniqueList<Building>();
        buildings.Add(lab);
        SetInstance(Field(typeof(BuildingManager), "_buildings"), manager, buildings);
        InjectStatic(Field(typeof(LazyManager<BuildingManager>), "_current"), manager);

        labRef = new BuildingRefDto { AssetId = 4242, X = 11, Y = 5, Z = 33, Rotation = 2, Shape = 0 };
        return lab;
    }

    private static void E10_ResearchIdZero_Host_NoMutation()
    {
        CleanupWorld();
        var lab = MakeLab(out var labRef);
        var sentinel = new Item();
        var required = (Dictionary<Item, int>)Field(typeof(Lab), "_itemToRequiredCount").GetValue(lab);
        required[sentinel] = 7;
        object priorResearch = Field(typeof(Lab), "_research").GetValue(lab);
        using var net = new NetEnv(host: true, active: true);
        MpOpContext.BeginApply();
        MutationJournal.Reset();
        MutationJournal.Open();
        try
        {
            Exception escaped = null;
            try
            {
                EconomyIntents.Handle(new NetMessage { Type = MsgType.LabResearchIntent, LabRef = labRef, ResearchId = 0 });
            }
            catch (Exception ex) { escaped = ex; }
            Check("E-10: host ResearchId=0 does not throw", escaped == null, escaped?.GetType().Name);
            Check("E-10: host ResearchId=0 rejected before mutation (research_not_unlocked)",
                MpOpContext.RejectedThisOp && MpOpContext.RejectReason == "research_not_unlocked" && !MpOpContext.PartialApply,
                $"rejected={MpOpContext.RejectedThisOp}/{MpOpContext.RejectReason} partial={MpOpContext.PartialApply}");
            Check("E-10: lab research and required-items untouched (setter never entered)",
                ReferenceEquals(Field(typeof(Lab), "_research").GetValue(lab), priorResearch)
                && required.Count == 1 && required.ContainsKey(sentinel) && required[sentinel] == 7,
                $"researchSame={ReferenceEquals(Field(typeof(Lab), "_research").GetValue(lab), priorResearch)} required={required.Count}");
            Check("E-10: ResolveResult(true)==Rejected, taint not active",
                MpOpContext.ResolveResult(true) == ApplyResult.Rejected && !MpTaint.Active,
                $"result={MpOpContext.ResolveResult(true)} taint={MpTaint.Active}");

            // non-zero unknown id: also rejected pre-mutation by the live host
            MpOpContext.EndOp();
            MpOpContext.BeginApply();
            Exception escaped2 = null;
            try
            {
                EconomyIntents.Handle(new NetMessage { Type = MsgType.LabResearchIntent, LabRef = labRef, ResearchId = 987654 });
            }
            catch (Exception ex) { escaped2 = ex; }
            Check("E-10: unknown non-zero ResearchId rejected pre-mutation",
                escaped2 == null && MpOpContext.RejectedThisOp && !MpOpContext.PartialApply
                && (MpOpContext.RejectReason == "research_not_unlocked" || MpOpContext.RejectReason == "no_rights_other_company")
                && ReferenceEquals(Field(typeof(Lab), "_research").GetValue(lab), priorResearch),
                $"escaped={escaped2?.GetType().Name} rejected={MpOpContext.RejectedThisOp}/{MpOpContext.RejectReason}");
        }
        finally
        {
            MpOpContext.EndOp();
            MutationJournal.Close();
        }
    }

    // ===================== H-8 / H-10 =====================

    private static void H8_NullNestedCollections()
    {
        CompanyRegistry.LoadFrom(new List<CompanyRecord> { CompanyRecordOf("c", 1, true), CompanyRecordOf("s", 2) }, new List<PlayerBinding>(), "separate");
        ContractRegistry.ResetForTest();
        ContractRegistry.NowProvider = () => 100.0;

        // null FirstRights value (valid JSON, malformed state)
        ContractRegistry.LoadFromJson("{\"Deliverers\":{\"c|5\":{\"s\":100}},\"FirstRights\":{\"c|5\":null}}");
        string firstEx = null;
        try { ContractRegistry.TrySign("s", "c", 5, out _); }
        catch (Exception ex) { firstEx = ex.GetType().Name + ": " + ex.Message; }
        Check("H-8 probe: null FirstRights value must not crash TrySign", firstEx == null, firstEx ?? "ok");

        // null nested Deliverers value
        ContractRegistry.ResetForTest();
        ContractRegistry.NowProvider = () => 100.0;
        ContractRegistry.LoadFromJson("{\"Deliverers\":{\"c|5\":null}}");
        string delEx = null;
        try { ContractRegistry.TrySign("s", "c", 5, out _); }
        catch (Exception ex) { delEx = ex.GetType().Name + ": " + ex.Message; }
        Check("H-8 probe: null Deliverers value must not crash TrySign", delEx == null, delEx ?? "ok");

        // the listed H-8 cases still work after sanitization
        ContractRegistry.ResetForTest();
        ContractRegistry.LoadFromJson("{\"NextId\":2147483647,\"Contracts\":[null," +
            "{\"Id\":1,\"ItemId\":5,\"CustomerGuid\":\"c\",\"SupplierGuid\":\"s\",\"SignedAt\":100,\"ExpiresAt\":\"NaN\",\"Satisfaction\":\"NaN\",\"VisitDays\":null,\"Active\":true}," +
            "{\"Id\":1,\"ItemId\":6,\"CustomerGuid\":\"c\",\"SupplierGuid\":\"s\",\"SignedAt\":100,\"ExpiresAt\":160,\"Satisfaction\":50,\"VisitDays\":null,\"Active\":true}]}");
        var loaded = ContractRegistry.Snapshot();
        bool sane = loaded.Count == 2 && loaded[0].Id != loaded[1].Id;
        foreach (var c in loaded)
            sane &= c != null && c.VisitDays != null && c.Id > 0 && !double.IsNaN(c.ExpiresAt) && c.Satisfaction >= 0f && c.Satisfaction <= 100f;
        Check("H-8: null contract/NaN/duplicate-id JSON sanitized to 2 distinct sane contracts", sane, $"count={loaded.Count}");
        string activeEx = null;
        try { ContractRegistry.ActiveFor("c", 5); ContractRegistry.ActiveFor("c", 6); } catch (Exception ex) { activeEx = ex.Message; }
        Check("H-8: ActiveFor on sanitized state does not throw", activeEx == null, activeEx ?? "ok");
    }

    private static void H8_NextIdExhausted_FailClosed()
    {
        CompanyRegistry.LoadFrom(new List<CompanyRecord> { CompanyRecordOf("c", 1, true), CompanyRecordOf("s", 2) }, new List<PlayerBinding>(), "separate");
        ContractRegistry.ResetForTest();
        ContractRegistry.NowProvider = () => 100.0;
        ContractRegistry.OnDelivery("s", "c", 5, 2.0, 1f);
        ContractRegistry.LoadFromJson("{\"NextId\":2147483647,\"Deliverers\":{\"c|5\":{\"s\":100}},\"FirstRights\":{\"c|5\":{\"SupplierGuid\":\"s\",\"Until\":107}}}");
        string ex = null;
        bool signed = true;
        string reason = null;
        try { signed = ContractRegistry.TrySign("s", "c", 5, out reason); }
        catch (Exception e) { ex = e.GetType().Name + ": " + e.Message; }
        Check("H-8: NextId=int.MaxValue => TrySign fails closed (no overflow, reason apply_error)",
            ex == null && !signed && reason == "apply_error", $"ex={ex} signed={signed} reason={reason}");
    }

    private static void H10_Fingerprint_Expiry_RoundTrip()
    {
        CompanyRegistry.LoadFrom(new List<CompanyRecord> { CompanyRecordOf("c", 1, true), CompanyRecordOf("s", 2) }, new List<PlayerBinding>(), "separate");
        ContractRegistry.ResetForTest();
        double clock = 100.0;
        ContractRegistry.NowProvider = () => clock;
        ContractRegistry.SeedForTest(new ContractRecord
        {
            Id = 1, ItemId = 5, CustomerGuid = "c", SupplierGuid = "s",
            SignedAt = 40.0, ExpiresAt = 100.0, Satisfaction = 70f, Active = true, LastEvalAt = 100.0,
        });
        long before = ContractRegistry.Fingerprint();
        bool renewed = ContractRegistry.TryRenew(1, "s", out string reason);
        long after = ContractRegistry.Fingerprint();
        Check("H-10: TryRenew succeeds but changes only ExpiresAt => fingerprint changes",
            renewed && reason == null && ContractRegistry.Snapshot()[0].ExpiresAt == 160.0 && before != after,
            $"renewed={renewed}/{reason} expires={ContractRegistry.Snapshot()[0].ExpiresAt} before={before} after={after}");

        string json = ContractRegistry.SnapshotJson();
        ContractRegistry.ResetForTest();
        ContractRegistry.NowProvider = () => clock;
        ContractRegistry.LoadFromJson(json);
        long afterRoundTrip = ContractRegistry.Fingerprint();
        Check("H-10: snapshot JSON round-trip preserves ExpiresAt fingerprint (no false STATE-CHECK)",
            afterRoundTrip == after && ContractRegistry.Snapshot()[0].ExpiresAt == 160.0,
            $"after={after} roundTrip={afterRoundTrip} expires={ContractRegistry.Snapshot()[0].ExpiresAt}");

        ContractRegistry.Snapshot()[0].Satisfaction = 99f;
        long afterSatisfaction = ContractRegistry.Fingerprint();
        Check("H-10: Satisfaction-only change does not churn fingerprint (by design)",
            afterSatisfaction == afterRoundTrip, $"before={afterRoundTrip} after={afterSatisfaction}");
    }

    // ===================== H-4 / H-5 =====================

    private static void H3_PenaltyWithoutPayer_NoReceiverCredit()
    {
        var inflationManager = (InflationManager)RuntimeHelpers.GetUninitializedObject(typeof(InflationManager));
        SetInstance(Field(typeof(InflationManager), "<ExpensesInflation>k__BackingField"), inflationManager, 1.0);
        SetInstance(Field(typeof(InflationManager), "<IncomeInflation>k__BackingField"), inflationManager, 1.0);
        InjectStatic(Field(typeof(LazyManager<InflationManager>), "_current"), inflationManager);
        var customer = new Company { Id = 2 };
        customer.AddMoney(0.0, BudgetItem.Other, false);
        CompanyRegistry.LoadFrom(new List<CompanyRecord> { CompanyRecordOf("c", 2, true) }, new List<PlayerBinding>(), "separate");
        var manager = (CompanyManager)RuntimeHelpers.GetUninitializedObject(typeof(CompanyManager));
        SetInstance(Field(typeof(CompanyManager), "_idToCompany"), manager, new Dictionary<byte, Company> { { 2, customer } });
        SetInstance(Field(typeof(CompanyManager), "<CurrentCompany>k__BackingField"), manager, customer);
        InjectStatic(Field(typeof(Manager<CompanyManager>), "<Current>k__BackingField"), manager);
        ContractRegistry.ResetForTest();
        ContractRegistry.NowProvider = () => 100.0;
        ContractRegistry.SeedForTest(new ContractRecord
        {
            Id = 1, ItemId = 5, CustomerGuid = "c", SupplierGuid = "gone",
            SignedAt = 40.0, ExpiresAt = 160.0, Satisfaction = 70f, Active = true, LastEvalAt = 100.0,
        });
        bool ok = ContractRegistry.TryTerminate(1, "gone", out string reason);
        var rec = ContractRegistry.Snapshot()[0];
        Check("H-3 behavioural: terminate with missing payer ends contract but does NOT credit receiver",
            ok && reason == null && !rec.Active && rec.EndReason == "manual"
            && Math.Abs(rec.EndedAt - 100.0) < 1e-9 && Math.Abs(customer.Money) < 1e-9,
            $"ok={ok}/{reason} active={rec.Active} reason={rec.EndReason} endedAt={rec.EndedAt} receiverMoney={customer.Money}");
    }

    private static (Headquarters Hq, Company Main) MakeHeadquarters(Company main, int level, double value)
    {
        SetInstance(Field(typeof(Company), "<Value>k__BackingField"), main, value);
        var hq = (Headquarters)RuntimeHelpers.GetUninitializedObject(typeof(Headquarters));
        SetCachedPtr(hq, (IntPtr)1);
        SetInstance(Field(typeof(Headquarters), "_level"), hq, level);
        SetInstance(Field(typeof(Building), "_company"), hq, main);
        var shared = (HeadquarterSharedData)RuntimeHelpers.GetUninitializedObject(typeof(HeadquarterSharedData));
        SetInstance(Field(typeof(HeadquarterSharedData), "<LevelToLivery>k__BackingField"), shared, new Dictionary<int, BuildingLivery>());
        SetInstance(Field(typeof(Building), "_sharedData"), hq, shared);
        SetInstance(Field(typeof(Company), "<Headquarters>k__BackingField"), main, hq);
        return (hq, main);
    }

    private static void H4_HqUpgrade_ThrowAfterLevelIncrement()
    {
        using var _ = new NetEnv(host: true, active: true);
        var world = InstallMoneyWorld(1.0, (1, MainGuid, 1000000.0));
        var main = world[MainGuid];
        var (hq, _) = MakeHeadquarters(main, 1, 4000000.0);
        // Synthetic reachable throw AFTER Level was incremented: a subscriber on the
        // DemandPriceMultiplierChanged event invoked by the Level setter.
        hq.DemandPriceMultiplierChanged += (sender, oldValue, newValue) => throw new InvalidOperationException("retest-injected-subscriber-failure");
        MpOpContext.BeginOp(1, 0, 0, "", 1);
        MutationJournal.Reset();
        MutationJournal.Open();
        try
        {
            Exception escaped = null;
            try
            {
                InvokeStatic(typeof(ModEntry), "HandleHqUpgradeIntent",
                    new NetMessage { Type = MsgType.HqUpgradeIntent, HqCompanyId = 1, CompanyId = 1 }, 0);
            }
            catch (Exception ex) { escaped = ex; }
            Check("H-4 behavioural: throw after Level++ is swallowed by handler", escaped == null, escaped?.GetType().Name + ": " + escaped?.Message);
            Check("H-4 behavioural: Level was incremented and stays 2 (not rolled back)", hq.Level == 2, $"level={hq.Level}");
            Check("H-4 behavioural: caught post-mutation failure becomes Failed/partial (Fail), not Rejected",
                MpOpContext.PartialApply && !MpOpContext.RejectedThisOp && MpOpContext.ResolveResult(true) == ApplyResult.Failed,
                $"partial={MpOpContext.PartialApply} rejected={MpOpContext.RejectedThisOp} result={MpOpContext.ResolveResult(true)}");
            Check("H-4 behavioural: MutationJournal incomplete => Rollback()=false => taint path (not honest rollback)",
                !MutationJournal.Usable && !MutationJournal.Rollback(),
                $"usable={MutationJournal.Usable} rollback={false}");
        }
        finally
        {
            MpOpContext.EndOp();
            MutationJournal.Close();
        }
    }

    private static void H5_CityFund_FundThrow_TaintAndRefund()
    {
        // City.Fund() throws in headless (TimeManager/WorldSettings are Unity-backed): exactly
        // the "Fund() throws after the company was charged" shape H-5 protects against.
        var payer = new Company { Id = 9 };
        payer.AddMoney(1000.0, BudgetItem.Other, false);
        var city = (City)RuntimeHelpers.GetUninitializedObject(typeof(City));
        MutationJournal.Reset();
        MutationJournal.Open();
        Exception ex = null;
        try
        {
            CityFundIntentSteps.ChargeAndFund(city, null, payer, 100.0);
        }
        catch (Exception e) { ex = e; }
        try
        {
            Check("H-5 behavioural: Fund() throw after charge propagates", ex != null, ex?.GetType().Name + ": " + ex?.Message);
            Check("H-5 behavioural: charged money was refunded (payer back to 1000)", Math.Abs(payer.Money - 1000.0) < 1e-6, $"money={payer.Money}");
            Check("H-5 behavioural: NoteUncovered makes Rollback() fail closed (taint/partial, not honest failure)",
                !MutationJournal.Usable && !MutationJournal.Rollback(),
                $"usable={MutationJournal.Usable}");
        }
        finally
        {
            MutationJournal.Close();
        }
    }

    // ===================== light source / lifecycle guards =====================

    private static string ReadSrc(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            string root = dir;
            string candidate = Path.Combine(new[] { root }.Concat(parts).ToArray());
            if (Directory.Exists(Path.Combine(root, "src", "VoxelTycoonMP"))) return File.ReadAllText(candidate);
            var parent = Directory.GetParent(dir);
            dir = parent?.FullName;
        }
        throw new DirectoryNotFoundException("repo root not found");
    }

    private static void SourceGuards_E05_E07_E08_H4_H5()
    {
        string uiCity = ReadSrc("src", "VoxelTycoonMP.Ui", "Windows", "PlayersWindow", "PlayersWindow.Contracts.City.cs");
        string ui = ReadSrc("src", "VoxelTycoonMP.Ui", "Windows", "PlayersWindow", "PlayersWindow.Contracts.cs");
        int toHostCalls = CountOf(uiCity + ui, "CityIdMap.ToHost(");
        int claimReads = CountOf(uiCity + ui, "CityClaimCompany(");
        bool rawLeft = uiCity.Contains("CityClaimCompany(demand.City.Id") || ui.Contains("CityClaimCompany(deal.City.Id");
        Check("E-05: all 3 CityClaimCompany reads use CityIdMap.ToHost and no raw id remains",
            toHostCalls == 3 && claimReads == 3 && !rawLeft, $"toHostCalls={toHostCalls} claimReads={claimReads} rawLeft={rawLeft}");

        string migration = ReadSrc("src", "VoxelTycoonMP", "Core", "Session", "ModeMigration.cs");
        int doneIdx = migration.IndexOf("_current.State = MigrationState.Done;", StringComparison.Ordinal);
        int rebindIdx = migration.IndexOf("RebindJournalAfterMigration(migrationSlot);", StringComparison.Ordinal);
        int unblockIdx = migration.IndexOf("_mutationsBlocked = false;", doneIdx, StringComparison.Ordinal);
        Check("E-07: journal rebind is called after State=Done and before mutations unblocked in Begin",
            doneIdx > 0 && rebindIdx > doneIdx && unblockIdx > rebindIdx, $"done={doneIdx} rebind={rebindIdx} unblock={unblockIdx}");

        string update = ReadSrc("src", "VoxelTycoonMP", "ModEntry", "ModEntry.Update.cs");
        int solo = update.IndexOf("SessionController.Role == SessionRole.Off && CompanyRegistry.IsSeparate", StringComparison.Ordinal);
        string soloBlock = solo >= 0 ? update.Substring(solo, Math.Min(400, update.Length - solo)) : "";
        Check("E-08: solo branch calls TickSoloContracts + ContractBadges.Tick; TickSoloContracts calls TickHost+NotifyChanges",
            soloBlock.Contains("TickSoloContracts();") && soloBlock.Contains("ContractBadges.Tick();")
            && update.Contains("ContractRegistry.TickHost();") && update.Contains("ContractSync.NotifyChanges();"));

        string intents = ReadSrc("src", "VoxelTycoonMP", "ModEntry", "ModEntry.Intents.cs");
        string citySteps = ReadSrc("src", "VoxelTycoonMP", "Economy", "CityFundIntentSteps.cs");
        string hq = Slice(intents, "private static void HandleHqUpgradeIntent", "private const float MaxReplacementMoneyThreshold");
        int catchHq = hq.IndexOf("catch (Exception ex)", StringComparison.Ordinal);
        string hqCatch = catchHq >= 0 ? hq.Substring(catchHq) : "";
        Check("H-4 source: NoteUncovered before Upgrade, mutated set before call, catch uses Fail not Reject",
            hq.IndexOf("NoteUncovered(\"hq upgrade; not invertible\")", StringComparison.Ordinal) is int nu && nu >= 0
            && nu < hq.IndexOf("headquarters.Upgrade()", StringComparison.Ordinal)
            && hq.IndexOf("mutated = true;", StringComparison.Ordinal) < hq.IndexOf("headquarters.Upgrade()", StringComparison.Ordinal)
            && hqCatch.Contains("if (mutated)")
            && hqCatch.Contains("MpOpContext.Fail(\"apply_error\", \"HandleHqUpgradeIntent\", ex)")
            && hqCatch.IndexOf("MpOpContext.Fail(\"apply_error\"", StringComparison.Ordinal)
                < hqCatch.IndexOf("MpOpContext.Reject(\"apply_error\")", StringComparison.Ordinal));
        string fund = Slice(intents, "private static void HandleCityFundIntent", "private static double FundingPriceOf");
        int catchFund = fund.IndexOf("catch (Exception ex)", StringComparison.Ordinal);
        string fundCatch = catchFund >= 0 ? fund.Substring(catchFund) : "";
        Check("H-5 source: NoteUncovered before Fund(), fundingStarted before ChargeAndFund, catch Fail when started",
            citySteps.IndexOf("NoteUncovered(\"city fund; not invertible\")", StringComparison.Ordinal)
                < citySteps.IndexOf("selectedDemand.Fund()", StringComparison.Ordinal)
            && fund.IndexOf("fundingStarted = true;", StringComparison.Ordinal) is int fs && fs >= 0
            && fs < fund.IndexOf("CityFundIntentSteps.ChargeAndFund(", StringComparison.Ordinal)
            && fundCatch.Contains("if (fundingStarted)") && fundCatch.Contains("MpOpContext.Fail(\"apply_error\", \"HandleCityFundIntent\", ex)"));
    }

    private static int CountOf(string text, string needle)
    {
        int n = 0, i = 0;
        while ((i = text.IndexOf(needle, i, StringComparison.Ordinal)) >= 0) { n++; i += needle.Length; }
        return n;
    }

    private static string Slice(string text, string from, string to)
    {
        int a = text.IndexOf(from, StringComparison.Ordinal);
        if (a < 0) return "";
        int b = text.IndexOf(to, a, StringComparison.Ordinal);
        return b > a ? text.Substring(a, b - a) : text.Substring(a);
    }

    // ===================== OpJournal probe =====================

    private sealed class JournalProbe : IDisposable
    {
        private readonly FieldInfo _runningField = Field(typeof(OpJournal), "_running");
        private readonly FieldInfo _pathField = Field(typeof(OpJournal), "_journalPath");
        private readonly FieldInfo _committedField = Field(typeof(OpJournal), "_committed");
        private readonly FieldInfo _retainedField = Field(typeof(OpJournal), "_retainedChars");
        private readonly FieldInfo _flushedField = Field(typeof(OpJournal), "_flushedThroughSeq");
        private readonly FieldInfo _pendingField = Field(typeof(OpJournal), "_pendingTruncateSeq");
        private readonly FieldInfo _generationField = Field(typeof(OpJournal), "_writerGeneration");
        private readonly MethodInfo _flushMethod = typeof(OpJournal).GetMethod("FlushToDisk", StaticPrivate);
        private readonly string _path;
        private readonly int _oldRunning;
        private readonly string _oldPath;
        private readonly long _oldRetained;
        private readonly long _oldFlushed;
        private readonly long _oldPending;
        private readonly int _oldGeneration;
        private readonly ArrayList _oldEntries = new();

        public JournalProbe()
        {
            _path = Path.Combine(Path.GetTempPath(), "vtmp-retest-" + Guid.NewGuid().ToString("N") + ".log");
            _oldRunning = (int)_runningField.GetValue(null);
            _oldPath = (string)_pathField.GetValue(null);
            _oldRetained = (long)_retainedField.GetValue(null);
            _oldFlushed = (long)_flushedField.GetValue(null);
            _oldPending = (long)_pendingField.GetValue(null);
            _oldGeneration = (int)_generationField.GetValue(null);
            var committed = (IList)_committedField.GetValue(null);
            foreach (object entry in committed) _oldEntries.Add(entry);
            committed.Clear();
            _retainedField.SetValue(null, 0L);
            _flushedField.SetValue(null, 0L);
            _pendingField.SetValue(null, 0L);
            _pathField.SetValue(null, _path);
            _runningField.SetValue(null, 1);
            OperationStreams.OnWorldStarted();
            MpOpContext.EndOp();
            ModEntry.ReplayingJournal = false;
        }

        public List<OpJournal.ReplayEntry> Flush()
        {
            int generation = (int)_generationField.GetValue(null);
            _flushMethod.Invoke(null, new object[] { generation });
            return OpJournal.LoadDiskReplayEntriesAfter(0);
        }

        public void Dispose()
        {
            try
            {
                var committed = (IList)_committedField.GetValue(null);
                committed.Clear();
                foreach (object entry in _oldEntries) committed.Add(entry);
                _runningField.SetValue(null, _oldRunning);
                _pathField.SetValue(null, _oldPath);
                _retainedField.SetValue(null, _oldRetained);
                _flushedField.SetValue(null, _oldFlushed);
                _pendingField.SetValue(null, _oldPending);
                _generationField.SetValue(null, _oldGeneration);
                OperationStreams.OnWorldStarted();
                MpOpContext.EndOp();
                ModEntry.ReplayingJournal = false;
                if (File.Exists(_path)) File.Delete(_path);
            }
            catch (Exception)
            {
            }
        }
    }
}
