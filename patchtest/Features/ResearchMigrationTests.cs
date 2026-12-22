using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using VoxelTycoon;
using VoxelTycoon.Researches;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace PatchTest;

// E-01: смена режима партии не должна перезапускать завершённые/частично
// изученные исследования и повторно списывать PricePerDay. Детерминированные
// headless-проверки: split (completed/partial => Progress), патченные геттеры
// (completed => 0 остатка, Days дней, 100%), merge (bestProgress => ванильные
// CompletedDays), досев новой компании и round-trip split→merge→split.
internal static class ResearchMigrationTests
{
    private static int _failed;
    private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class ResearchSpec
    {
        public int Id;
        public int Days;
        public bool Completed;
        public int CompletedDays;
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("== Research migration (E-01) ==");
        FieldInfo rmField = typeof(LazyManager<ResearchManager>).GetField("_current", AnyStatic);
        FieldInfo libraryField = typeof(Manager<AssetLibrary>).GetField("<Current>k__BackingField", AnyStatic);
        if (rmField == null || libraryField == null)
        {
            Console.WriteLine("FAIL setup: reflection fields not found (rmField/libraryField)");
            return 1;
        }
        object oldRm = rmField.GetValue(null);
        object oldLibrary = libraryField.GetValue(null);
        try
        {
            Guard("split", Split_SeedsCompletedAndPartial);
            Guard("separate getters", SeparateGetters_CompletedAlwaysFinished);
            Guard("coop getters", CoopGetters_LegacyCompletedHealed);
            Guard("merge", Merge_TransfersBestProgressToVanilla);
            Guard("late seed", SeedCompany_LateCompanyGetsBaseProgress);
            Guard("sync progress", SyncVanillaProgress_NewlyCompletedAndPartial);
            Guard("legacy coop save", LegacyCoopSave_PartialProgressRecoveredOnSplit);
        }
        finally
        {
            ResearchManager_Complete_Patch.Applying = false;
            CompanyResearch.Clear();
            try { CompanyRegistry.LoadFrom(new List<CompanyRecord>(), new List<PlayerBinding>(), "coop"); } catch (Exception) { }
            rmField.SetValue(null, oldRm);
            libraryField.SetValue(null, oldLibrary);
        }
        Console.WriteLine(_failed == 0 ? "RESEARCH-MIGRATION: ALL OK" : $"RESEARCH-MIGRATION: {_failed} FAILED");
        return _failed == 0 ? 0 : 1;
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
            Console.WriteLine($"FAIL {name}: unhandled {ex}");
        }
    }

    private static void Check(string name, bool passed, string detail = null)
    {
        Console.WriteLine((passed ? "PASS " : "FAIL ") + name + (detail != null ? " :: " + detail : ""));
        if (!passed)
        {
            _failed++;
        }
    }

    // ---------- fake game state (headless: без Unity-конструкторов) ----------

    private static Research MakeResearch(int assetId, int days)
    {
        var research = (Research)RuntimeHelpers.GetUninitializedObject(typeof(Research));
        research.AssetId = assetId;
        typeof(Research).GetField("<Days>k__BackingField", AnyInstance).SetValue(research, days);
        return research;
    }

    private static ResearchManager MakeResearchManager(IReadOnlyList<ResearchSpec> specs, out Dictionary<int, Research> byId)
    {
        var rm = (ResearchManager)RuntimeHelpers.GetUninitializedObject(typeof(ResearchManager));
        var researches = new List<Research>();
        byId = new Dictionary<int, Research>();
        Type stateType = typeof(ResearchManager).GetNestedType("ResearchState", BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("ResearchManager.ResearchState not found");
        Type statesType = typeof(LazyDictionary<,>).MakeGenericType(typeof(Research), stateType);
        object states = Activator.CreateInstance(statesType);
        PropertyInfo indexer = statesType.GetProperty("Item", AnyInstance);
        PropertyInfo completedProperty = stateType.GetProperty("Completed", AnyInstance);
        PropertyInfo daysProperty = stateType.GetProperty("CompletedDays", AnyInstance);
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
        typeof(ResearchManager).GetField("_researches", AnyInstance).SetValue(rm, researches);
        typeof(ResearchManager).GetField("_states", AnyInstance).SetValue(rm, states);
        return rm;
    }

    private static AssetLibrary MakeAssetLibrary(IEnumerable<Research> researches)
    {
        var library = (AssetLibrary)RuntimeHelpers.GetUninitializedObject(typeof(AssetLibrary));
        var assets = new Dictionary<int, object>();
        foreach (Research research in researches)
        {
            assets[research.AssetId] = research;
        }
        typeof(AssetLibrary).GetField("_assets", AnyInstance).SetValue(library, assets);
        return library;
    }

    private static void Install(ResearchManager rm, AssetLibrary library = null)
    {
        typeof(LazyManager<ResearchManager>).GetField("_current", AnyStatic).SetValue(null, rm);
        if (library != null)
        {
            typeof(Manager<AssetLibrary>).GetField("<Current>k__BackingField", AnyStatic).SetValue(null, library);
        }
    }

    private static CompanyRecord Company(string guid, byte id, bool isMain = false)
    {
        return new CompanyRecord { Guid = guid, CompanyId = id, IsMain = isMain };
    }

    // ---------- 1. coop -> separate: Progress из ванильных CompletedDays ----------

    private static void Split_SeedsCompletedAndPartial()
    {
        CompanyResearch.Clear();
        var specs = new[]
        {
            new ResearchSpec { Id = 101, Days = 7, Completed = true, CompletedDays = 7 },
            new ResearchSpec { Id = 102, Days = 5, Completed = true, CompletedDays = 0 }, // completed без дней
            new ResearchSpec { Id = 103, Days = 6, Completed = false, CompletedDays = 2 }, // частичный
            new ResearchSpec { Id = 104, Days = 4, Completed = false, CompletedDays = 0 }, // не начинали
            new ResearchSpec { Id = 105, Days = 3, Completed = false, CompletedDays = 9 }, // > Days => clamp
        };
        ResearchManager rm = MakeResearchManager(specs, out _);
        Install(rm);
        CompanyRegistry.LoadFrom(new List<CompanyRecord> { Company("main", 1, true), Company("second", 2) },
            new List<PlayerBinding>(), "coop");
        CompanyResearch.SeedFromGlobalOnSeparation();
        // после split режим — separate; геттеры CompanyResearch отвечают по компании
        CompanyRegistry.LoadFrom(new List<CompanyRecord> { Company("main", 1, true), Company("second", 2) },
            new List<PlayerBinding>(), "separate");

        foreach (string company in new[] { "main", "second" })
        {
            Check($"split {company}: completed 101 (7/7) => progress=7, IsCompleted",
                CompanyResearch.IsCompleted(company, 101) && CompanyResearch.GetProgressDays(company, 101) == 7,
                $"completed={CompanyResearch.IsCompleted(company, 101)} progress={CompanyResearch.GetProgressDays(company, 101)}");
            Check($"split {company}: completed без CompletedDays 102 (Days=5) => progress=5",
                CompanyResearch.IsCompleted(company, 102) && CompanyResearch.GetProgressDays(company, 102) == 5,
                $"completed={CompanyResearch.IsCompleted(company, 102)} progress={CompanyResearch.GetProgressDays(company, 102)}");
            Check($"split {company}: частичный 103 => progress=2, не completed",
                !CompanyResearch.IsCompleted(company, 103) && CompanyResearch.GetProgressDays(company, 103) == 2,
                $"completed={CompanyResearch.IsCompleted(company, 103)} progress={CompanyResearch.GetProgressDays(company, 103)}");
            Check($"split {company}: нетронутый 104 => progress=0",
                CompanyResearch.GetProgressDays(company, 104) == 0,
                CompanyResearch.GetProgressDays(company, 104).ToString());
            Check($"split {company}: битый 105 (9 > Days=3) => progress=3",
                CompanyResearch.GetProgressDays(company, 105) == 3,
                CompanyResearch.GetProgressDays(company, 105).ToString());
        }

        // completed-без-дней (102) в отдельном режиме: остаток 0, а не Days
        object[] remainingArgs = { rm, MakeResearch(102, 5), 0, new UniqueList<Lab>() };
        bool runOriginal = (bool)Method(typeof(ResearchManager_GetRemainingDays_Patch), "Prefix")
            .Invoke(null, remainingArgs);
        Check("split: GetRemainingDays(completed 102 c progress=5) == 0",
            !runOriginal && (int)remainingArgs[2] == 0, $"runOriginal={runOriginal} remaining={remainingArgs[2]}");

        // повторный вызов seed не перетирает накопленный separate-прогресс
        CompanyResearch.IncrementProgress("main", 103);
        CompanyResearch.SeedFromGlobalOnSeparation();
        Check("split: повторный seed не перетирает separate-прогресс main/103",
            CompanyResearch.GetProgressDays("main", 103) == 3,
            CompanyResearch.GetProgressDays("main", 103).ToString());
    }

    // ---------- 2. separate: completed всегда завершён, даже без Progress ----------

    private static void SeparateGetters_CompletedAlwaysFinished()
    {
        CompanyResearch.Clear();
        CompanyRegistry.LoadFrom(new List<CompanyRecord> { Company("g", 1, true) },
            new List<PlayerBinding>(), "separate");
        // Баг-репорт E-01: Completed[g]={77}, Progress пуст (старый split/merge).
        CompanyResearch.LoadFrom(
            new Dictionary<string, List<int>> { { "g", new List<int> { 77 } } },
            new HashSet<int>(),
            new Dictionary<string, Dictionary<int, int>> { { "g", new Dictionary<int, int> { { 78, 3 } } } });
        Research r77 = MakeResearch(77, 7);
        Research r78 = MakeResearch(78, 7);
        Research r79 = MakeResearch(79, 7);

        MethodInfo remainingPrefix = Method(typeof(ResearchManager_GetRemainingDays_Patch), "Prefix");
        MethodInfo completedPrefix = Method(typeof(ResearchManager_GetCompletedDays_Patch), "Prefix");
        MethodInfo progressPrefix = Method(typeof(ResearchManager_GetProgress_Patch), "Prefix");

        object[] args77 = { null, r77, 0, new UniqueList<Lab>() };
        bool original77 = (bool)remainingPrefix.Invoke(null, args77);
        Check("separate: completed 77 без Progress => remaining 0 (было Days=7)",
            !original77 && (int)args77[2] == 0, $"runOriginal={original77} actual={args77[2]}");

        object[] days77 = { null, r77, 0 };
        bool daysOriginal77 = (bool)completedPrefix.Invoke(null, days77);
        Check("separate: completed 77 без Progress => GetCompletedDays=7 (не «0/7»)",
            !daysOriginal77 && (int)days77[2] == 7, $"actual={days77[2]}");

        object[] progress77 = { null, r77, 0f };
        bool progressOriginal77 = (bool)progressPrefix.Invoke(null, progress77);
        Check("separate: completed 77 без Progress => GetProgress=1",
            !progressOriginal77 && Math.Abs((float)progress77[2] - 1f) < 1e-6f, $"actual={progress77[2]}");

        object[] args78 = { null, r78, 0, new UniqueList<Lab>() };
        bool original78 = (bool)remainingPrefix.Invoke(null, args78);
        Check("separate: частичный 78 (3/7) => remaining 4", !original78 && (int)args78[2] == 4, $"actual={args78[2]}");
        object[] days78 = { null, r78, 0 };
        completedPrefix.Invoke(null, days78);
        Check("separate: частичный 78 => GetCompletedDays=3", (int)days78[2] == 3, $"actual={days78[2]}");
        object[] progress78 = { null, r78, 0f };
        progressPrefix.Invoke(null, progress78);
        Check("separate: частичный 78 => GetProgress=3/7",
            Math.Abs((float)progress78[2] - 3f / 7f) < 1e-6f, $"actual={progress78[2]}");

        object[] args79 = { null, r79, 0, new UniqueList<Lab>() };
        bool original79 = (bool)remainingPrefix.Invoke(null, args79);
        Check("separate: нетронутый 79 => remaining 7", !original79 && (int)args79[2] == 7, $"actual={args79[2]}");
    }

    // ---------- 3. coop: старый сейв с completed-флагом и потерянными днями ----------

    private static void CoopGetters_LegacyCompletedHealed()
    {
        CompanyResearch.Clear();
        CompanyRegistry.LoadFrom(new List<CompanyRecord> { Company("g", 1, true) },
            new List<PlayerBinding>(), "coop");
        ResearchManager rm = MakeResearchManager(new[]
        {
            new ResearchSpec { Id = 201, Days = 5, Completed = true, CompletedDays = 0 },
            new ResearchSpec { Id = 202, Days = 5, Completed = false, CompletedDays = 2 },
        }, out Dictionary<int, Research> byId);
        Install(rm);
        Research r201 = byId[201];
        Research r202 = byId[202];

        MethodInfo remainingPrefix = Method(typeof(ResearchManager_GetRemainingDays_Patch), "Prefix");
        MethodInfo completedPrefix = Method(typeof(ResearchManager_GetCompletedDays_Patch), "Prefix");
        MethodInfo progressPrefix = Method(typeof(ResearchManager_GetProgress_Patch), "Prefix");

        object[] remaining201 = { rm, r201, 5, new UniqueList<Lab>() };
        bool remaining201Original = (bool)remainingPrefix.Invoke(null, remaining201);
        Check("coop legacy: completed 201 (CompletedDays=0) => remaining 0",
            !remaining201Original && (int)remaining201[2] == 0, $"runOriginal={remaining201Original} actual={remaining201[2]}");

        object[] days201 = { rm, r201, 0 };
        bool days201Original = (bool)completedPrefix.Invoke(null, days201);
        Check("coop legacy: completed 201 => GetCompletedDays=5",
            !days201Original && (int)days201[2] == 5, $"runOriginal={days201Original} actual={days201[2]}");

        object[] progress201 = { rm, r201, 0f };
        bool progress201Original = (bool)progressPrefix.Invoke(null, progress201);
        Check("coop legacy: completed 201 => GetProgress=1",
            !progress201Original && Math.Abs((float)progress201[2] - 1f) < 1e-6f,
            $"runOriginal={progress201Original} actual={progress201[2]}");

        object[] remaining202 = { rm, r202, 3, new UniqueList<Lab>() };
        bool remaining202Original = (bool)remainingPrefix.Invoke(null, remaining202);
        Check("coop: частичный 202 идёт ванильным путём, остаток не тронут",
            remaining202Original && (int)remaining202[2] == 3, $"actual={remaining202[2]}");
        object[] days202 = { rm, r202, 2 };
        bool days202Original = (bool)completedPrefix.Invoke(null, days202);
        Check("coop: частичный 202 CompletedDays не тронут (2)", days202Original && (int)days202[2] == 2, $"actual={days202[2]}");
        object[] progress202 = { rm, r202, 0.4f };
        bool progress202Original = (bool)progressPrefix.Invoke(null, progress202);
        Check("coop: частичный 202 GetProgress не тронут",
            progress202Original && Math.Abs((float)progress202[2] - 0.4f) < 1e-6f, $"actual={progress202[2]}");
    }

    // ---------- 4. separate -> coop: bestProgress переносится в ванильные CompletedDays ----------

    private static void Merge_TransfersBestProgressToVanilla()
    {
        CompanyResearch.Clear();
        var specs = new[]
        {
            new ResearchSpec { Id = 301, Days = 7, Completed = true, CompletedDays = 0 },  // completed, дни потеряны
            new ResearchSpec { Id = 302, Days = 5, Completed = false, CompletedDays = 0 }, // частичный separate: best=3
            new ResearchSpec { Id = 303, Days = 6, Completed = false, CompletedDays = 1 }, // база coop=1, best separate=4
            new ResearchSpec { Id = 304, Days = 3, Completed = true, CompletedDays = 0 },  // completed, Progress=0
            new ResearchSpec { Id = 305, Days = 4, Completed = false, CompletedDays = 0 }, // нет прогресса
        };
        ResearchManager rm = MakeResearchManager(specs, out Dictionary<int, Research> byId);
        AssetLibrary library = MakeAssetLibrary(byId.Values);
        Install(rm, library);
        CompanyRegistry.LoadFrom(new List<CompanyRecord> { Company("a", 1, true), Company("b", 2) },
            new List<PlayerBinding>(), "separate");
        CompanyResearch.LoadFrom(
            new Dictionary<string, List<int>> { { "a", new List<int> { 301, 304 } }, { "b", new List<int>() } },
            null,
            new Dictionary<string, Dictionary<int, int>>
            {
                { "a", new Dictionary<int, int> { { 301, 7 }, { 302, 3 }, { 303, 4 }, { 304, 0 } } },
                { "b", new Dictionary<int, int> { { 301, 2 }, { 302, 1 }, { 303, 2 }, { 304, 1 } } },
            });

        string error = CallMergeResearch();
        Check("merge: завершился без ошибки", error == null, error ?? "<null>");
        Check("merge: completed 301 => ванильные CompletedDays=7",
            rm.GetCompletedDays(byId[301]) == 7, $"actual={rm.GetCompletedDays(byId[301])}");
        Check("merge: completed 304 (Progress=0 у A) => CompletedDays=Days=3",
            rm.GetCompletedDays(byId[304]) == 3, $"actual={rm.GetCompletedDays(byId[304])}");
        Check("merge: частичный 302 => bestProgress 3",
            rm.GetCompletedDays(byId[302]) == 3 && !rm.IsCompleted(byId[302]), $"actual={rm.GetCompletedDays(byId[302])}");
        Check("merge: частичный 303 => bestProgress 4 (не регрессирует к 0)",
            rm.GetCompletedDays(byId[303]) == 4 && !rm.IsCompleted(byId[303]), $"actual={rm.GetCompletedDays(byId[303])}");
        Check("merge: нетронутый 305 => 0",
            rm.GetCompletedDays(byId[305]) == 0, $"actual={rm.GetCompletedDays(byId[305])}");

        Dictionary<string, List<int>> snap = CompanyResearch.Snapshot();
        Check("merge: CompanyResearch.__coop_main__ = allUnlocked (301,304), без частичных",
            snap.TryGetValue(CompanyResearch.CoopMainKey, out List<int> coopIds)
                && coopIds.Contains(301) && coopIds.Contains(304)
                && !coopIds.Contains(302) && !coopIds.Contains(303));

        // coop: ванильные геттеры (и патченные Prefix-проверки completed) видят перенесённый прогресс
        CompanyRegistry.LoadFrom(new List<CompanyRecord> { Company("a", 1, true) },
            new List<PlayerBinding>(), "coop");
        Check("merge+coop: remaining 301=0, 304=0, 302=2, 303=2",
            rm.GetRemainingDays(byId[301]) == 0 && rm.GetRemainingDays(byId[304]) == 0
                && rm.GetRemainingDays(byId[302]) == 2 && rm.GetRemainingDays(byId[303]) == 2,
            $"301={rm.GetRemainingDays(byId[301])} 304={rm.GetRemainingDays(byId[304])} "
                + $"302={rm.GetRemainingDays(byId[302])} 303={rm.GetRemainingDays(byId[303])}");

        // round-trip: следующий split пересеивает Progress уже из нормализованной ванили
        CompanyResearch.SeedFromGlobalOnSeparation();
        CompanyRegistry.LoadFrom(new List<CompanyRecord> { Company("a", 1, true) },
            new List<PlayerBinding>(), "separate");
        Check("round-trip split: a: 301 completed/7, 304 completed/3, 302=3, 303=4, 305=0",
            CompanyResearch.IsCompleted("a", 301) && CompanyResearch.GetProgressDays("a", 301) == 7
                && CompanyResearch.IsCompleted("a", 304) && CompanyResearch.GetProgressDays("a", 304) == 3
                && !CompanyResearch.IsCompleted("a", 302) && CompanyResearch.GetProgressDays("a", 302) == 3
                && !CompanyResearch.IsCompleted("a", 303) && CompanyResearch.GetProgressDays("a", 303) == 4
                && CompanyResearch.GetProgressDays("a", 305) == 0,
            $"301={CompanyResearch.GetProgressDays("a", 301)}/c={CompanyResearch.IsCompleted("a", 301)} "
                + $"304={CompanyResearch.GetProgressDays("a", 304)}/c={CompanyResearch.IsCompleted("a", 304)} "
                + $"302={CompanyResearch.GetProgressDays("a", 302)} 303={CompanyResearch.GetProgressDays("a", 303)} "
                + $"305={CompanyResearch.GetProgressDays("a", 305)}");

        object[] remaining301 = { rm, byId[301], 0, new UniqueList<Lab>() };
        Method(typeof(ResearchManager_GetRemainingDays_Patch), "Prefix").Invoke(null, remaining301);
        object[] remaining303 = { rm, byId[303], 0, new UniqueList<Lab>() };
        Method(typeof(ResearchManager_GetRemainingDays_Patch), "Prefix").Invoke(null, remaining303);
        Check("round-trip split: remaining 301=0, 303=2",
            (int)remaining301[2] == 0 && (int)remaining303[2] == 2,
            $"301={remaining301[2]} 303={remaining303[2]}");
    }

    // ---------- 5. поздний досев компании (гость после split) получает базу, не чужой прогресс ----------

    private static void SeedCompany_LateCompanyGetsBaseProgress()
    {
        CompanyResearch.Clear();
        var specs = new[]
        {
            new ResearchSpec { Id = 401, Days = 7, Completed = true, CompletedDays = 7 },
            new ResearchSpec { Id = 402, Days = 5, Completed = false, CompletedDays = 2 },
            new ResearchSpec { Id = 403, Days = 4, Completed = true, CompletedDays = 0 }, // completed без дней
            new ResearchSpec { Id = 404, Days = 6, Completed = false, CompletedDays = 8 }, // clamp
        };
        ResearchManager rm = MakeResearchManager(specs, out _);
        Install(rm);
        CompanyRegistry.LoadFrom(new List<CompanyRecord> { Company("a", 1, true) },
            new List<PlayerBinding>(), "coop");
        CompanyResearch.SeedFromGlobalOnSeparation();
        CompanyRegistry.LoadFrom(new List<CompanyRecord> { Company("a", 1, true), Company("b", 2) },
            new List<PlayerBinding>(), "separate");
        // у a уже свой separate-прогресс по 402 (2 -> 4); новая компания b не должна его получить
        CompanyResearch.IncrementProgress("a", 402);
        CompanyResearch.IncrementProgress("a", 402);
        CompanyResearch.SeedCompany("b");
        Check("late seed b: completed 401 => 7; 403 (без дней) => 4",
            CompanyResearch.IsCompleted("b", 401) && CompanyResearch.GetProgressDays("b", 401) == 7
                && CompanyResearch.IsCompleted("b", 403) && CompanyResearch.GetProgressDays("b", 403) == 4,
            $"401={CompanyResearch.GetProgressDays("b", 401)}/c={CompanyResearch.IsCompleted("b", 401)} "
                + $"403={CompanyResearch.GetProgressDays("b", 403)}/c={CompanyResearch.IsCompleted("b", 403)}");
        Check("late seed b: частичный 402 => база 2, не прогресс a (4)",
            CompanyResearch.GetProgressDays("b", 402) == 2 && CompanyResearch.GetProgressDays("a", 402) == 4,
            $"b={CompanyResearch.GetProgressDays("b", 402)} a={CompanyResearch.GetProgressDays("a", 402)}");
        Check("late seed b: битый 404 clamp => 6", CompanyResearch.GetProgressDays("b", 404) == 6,
            CompanyResearch.GetProgressDays("b", 404).ToString());
        // повторный досев a (Completed уже непуст) не трогает его отдельный прогресс
        CompanyResearch.SeedCompany("a");
        Check("late seed a: повторный seed не перетирает прогресс a/402=4",
            CompanyResearch.GetProgressDays("a", 402) == 4, CompanyResearch.GetProgressDays("a", 402).ToString());
    }

    // ---------- 6. SyncVanillaProgress: тема завершена только в separate (ваниль ещё не Complete) ----------

    // Полный MergeResearch для «ещё не completed в ванили» headless не поднять: rm.Complete
    // вызывает LazyManager<TimeManager>.Current.WorldTime -> UnityEngine.Time (ECall).
    // Поэтому полный merge-тест выше предзавершает ванильные темы (legacy-состояние), а
    // ветку allUnlocked-без-ванильного-Complete проверяем прямой записью прогресса.
    private static void SyncVanillaProgress_NewlyCompletedAndPartial()
    {
        CompanyResearch.Clear();
        CompanyRegistry.LoadFrom(new List<CompanyRecord> { Company("a", 1, true) },
            new List<PlayerBinding>(), "separate");
        ResearchManager rm = MakeResearchManager(new[]
        {
            new ResearchSpec { Id = 501, Days = 4, Completed = false, CompletedDays = 0 }, // completed только в separate
            new ResearchSpec { Id = 502, Days = 5, Completed = false, CompletedDays = 0 }, // частичный separate=2
            new ResearchSpec { Id = 503, Days = 6, Completed = false, CompletedDays = 1 }, // база 1, separate=4
            new ResearchSpec { Id = 504, Days = 3, Completed = true, CompletedDays = 0 },  // vanilla completed без дней
        }, out Dictionary<int, Research> byId);
        var allUnlocked = new HashSet<int> { 501, 504 };
        var bestProgress = new Dictionary<int, int> { { 501, 4 }, { 502, 2 }, { 503, 4 }, { 504, 1 } };
        int synced = ModeMigration.SyncVanillaProgress(rm, new List<Research>(byId.Values), allUnlocked, bestProgress);
        Check("sync: записаны все 4 исследования", synced == 4, synced.ToString());
        Check("sync: allUnlocked 501 (ваниль ещё не completed) => CompletedDays=Days=4",
            rm.GetCompletedDays(byId[501]) == 4, $"actual={rm.GetCompletedDays(byId[501])}");
        Check("sync: частичный 502 => 2", rm.GetCompletedDays(byId[502]) == 2, $"actual={rm.GetCompletedDays(byId[502])}");
        Check("sync: частичный 503 => 4 (не меньше ванильной базы 1)",
            rm.GetCompletedDays(byId[503]) == 4, $"actual={rm.GetCompletedDays(byId[503])}");
        Check("sync: completed 504 => Days=3", rm.GetCompletedDays(byId[504]) == 3, $"actual={rm.GetCompletedDays(byId[504])}");
    }

    // ---------- 7. старый coop-сейв после багового merge: bestProgress только в __coop_main__ ----------

    private static void LegacyCoopSave_PartialProgressRecoveredOnSplit()
    {
        CompanyResearch.Clear();
        CompanyRegistry.LoadFrom(new List<CompanyRecord> { Company("main", 1, true) },
            new List<PlayerBinding>(), "coop");
        CompanyResearch.LoadFrom(
            new Dictionary<string, List<int>> { { CompanyResearch.CoopMainKey, new List<int> { 601 } } },
            null,
            new Dictionary<string, Dictionary<int, int>>
            {
                { CompanyResearch.CoopMainKey, new Dictionary<int, int> { { 601, 7 }, { 602, 2 } } },
            });
        ResearchManager rm = MakeResearchManager(new[]
        {
            new ResearchSpec { Id = 601, Days = 7, Completed = true, CompletedDays = 0 },
            new ResearchSpec { Id = 602, Days = 5, Completed = false, CompletedDays = 0 },
            new ResearchSpec { Id = 603, Days = 4, Completed = false, CompletedDays = 1 },
        }, out _);
        Install(rm);
        CompanyResearch.SeedFromGlobalOnSeparation();
        CompanyRegistry.LoadFrom(new List<CompanyRecord> { Company("main", 1, true) },
            new List<PlayerBinding>(), "separate");
        Check("legacy coop-сейв: completed 601 => Days=7 и Progress=7",
            CompanyResearch.IsCompleted("main", 601) && CompanyResearch.GetProgressDays("main", 601) == 7,
            $"completed={CompanyResearch.IsCompleted("main", 601)} progress={CompanyResearch.GetProgressDays("main", 601)}");
        Check("legacy coop-сейв: частичный 602 из __coop_main__ => Progress=2",
            !CompanyResearch.IsCompleted("main", 602) && CompanyResearch.GetProgressDays("main", 602) == 2,
            $"completed={CompanyResearch.IsCompleted("main", 602)} progress={CompanyResearch.GetProgressDays("main", 602)}");
        Check("legacy coop-сейв: частичный 603 из ванильных CompletedDays => Progress=1",
            CompanyResearch.GetProgressDays("main", 603) == 1,
            CompanyResearch.GetProgressDays("main", 603).ToString());
    }

    private static string CallMergeResearch()
    {
        MethodInfo merge = typeof(ModeMigration).GetMethod("MergeResearch", AnyStatic)
            ?? throw new InvalidOperationException("ModeMigration.MergeResearch not found");
        try
        {
            return (string)merge.Invoke(null, null);
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            throw ex.InnerException;
        }
    }

    private static MethodInfo Method(Type type, string name)
    {
        return type.GetMethod(name, AnyStatic)
            ?? throw new InvalidOperationException($"{type.Name}.{name} not found");
    }
}
