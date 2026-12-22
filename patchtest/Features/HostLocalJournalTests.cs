using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Cities;
using VoxelTycoon.Deposits;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Researches;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace PatchTest;

// E-04: хост-локальные экономические действия пишутся в OpJournal (WorldSeq + trusted
// HostLocal header) и восстанавливаются краш-реплеем; гостевые интенты, активный
// клиент, открытая операция и сам реплей не журналируются повторно.
internal static class HostLocalJournalTests
{
    private static int _failed;

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const BindingFlags StaticPrivate = BindingFlags.Static | BindingFlags.NonPublic;

    private const string MainGuid = "11111111111111111111111111111111";

    private const string CustomerGuid = "22222222222222222222222222222222";

    private const int ContractItemId = 7;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else
        {
            _failed++;
            Console.WriteLine("  FAIL  " + name);
        }
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- E-04 host-local economy journal --");
        Func<double> savedNowProvider = ContractRegistry.NowProvider;
        ContractRegistry.NowProvider = () => 100.0;
        try
        {
            Helper_AppendAndGuards();
            Loans_HostLocalJournalAndReplay();
            Headquarters_HostLocalJournalAndReplay();
            Contracts_HostLocalJournalAndReplay();
            CityFund_HostLocalJournal();
            DepositSlot_HostLocalJournalAndReplay();
            LabResearch_HostLocalJournalAndReplay();
            RegionUnlock_HostLocalJournal();
            SourceGuards();
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  host-local journal suite crashed: " + ex);
            return 1;
        }
        finally
        {
            ContractRegistry.NowProvider = savedNowProvider;
            CleanupWorld();
            ModEntry.ReplayingJournal = false;
            MpOpContext.EndOp();
            HostPeerRegistry.Clear();
        }
    }

    // ================= общие помощники =================

    private static readonly List<(FieldInfo Field, object Previous)> _injected = new();

    private static FieldInfo Field(Type type, string name)
    {
        var field = type.GetField(name, Any);
        if (field == null)
        {
            throw new InvalidOperationException($"field {type.Name}.{name} not found");
        }
        return field;
    }

    // Поля подменяем DynamicMethod'ами (stfld/stsfld), а не FieldInfo.SetValue:
    // SetValue дёргает статический конструктор объявляющего типа, а у CompanyManager
    // cctor делает Shader.PropertyToID(...) → ECall SecurityException в plain dotnet
    // (тот же приём, что в аудиторских EconAuditTests).
    private static void SetInstance(FieldInfo field, object target, object value)
    {
        var dm = new DynamicMethod("HostLocalJournalSetInstance", typeof(void),
            new[] { typeof(object), typeof(object) }, typeof(HostLocalJournalTests).Module, skipVisibility: true);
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
        var dm = new DynamicMethod("HostLocalJournalSetStatic", typeof(void),
            new[] { typeof(object) }, typeof(HostLocalJournalTests).Module, skipVisibility: true);
        var il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        if (field.FieldType.IsValueType)
        {
            il.Emit(OpCodes.Unbox_Any, field.FieldType);
        }
        else
        {
            il.Emit(OpCodes.Castclass, field.FieldType);
        }
        il.Emit(OpCodes.Stsfld, field);
        il.Emit(OpCodes.Ret);
        ((Action<object>)dm.CreateDelegate(typeof(Action<object>)))(value);
    }

    private static void EmitConvert(ILGenerator il, Type type)
    {
        if (type.IsValueType)
        {
            il.Emit(OpCodes.Unbox_Any, type);
        }
        else
        {
            il.Emit(OpCodes.Castclass, type);
        }
    }

    private static void InjectStatic(FieldInfo field, object value)
    {
        _injected.Add((field, field.GetValue(null)));
        SetStaticField(field, value);
    }

    private static void RestoreInjected()
    {
        for (int i = _injected.Count - 1; i >= 0; i--)
        {
            SetStaticField(_injected[i].Field, _injected[i].Previous);
        }
        _injected.Clear();
    }

    private static object InvokeStatic(Type type, string method, params object[] args)
    {
        var info = type.GetMethod(method, StaticPrivate);
        if (info == null)
        {
            throw new InvalidOperationException($"static method {type.Name}.{method} not found");
        }
        return info.Invoke(null, args);
    }

    private static void InvokePatch(string classFullName, string method, params object[] args)
    {
        var type = typeof(ModEntry).Assembly.GetType("VoxelTycoonMP.Patches." + classFullName);
        if (type == null)
        {
            throw new InvalidOperationException($"patch class {classFullName} not found");
        }
        InvokeStatic(type, method, args);
    }

    private static void SetCachedPtr(object target, IntPtr pointer)
    {
        var field = typeof(UnityEngine.Object).GetField("m_CachedPtr", BindingFlags.Instance | BindingFlags.NonPublic);
        var dm = new DynamicMethod("HostLocalJournalSetCachedPtr", typeof(void),
            new[] { typeof(UnityEngine.Object), typeof(IntPtr) },
            typeof(HostLocalJournalTests).Module, skipVisibility: true);
        var il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, field);
        il.Emit(OpCodes.Ret);
        var setter = (Action<UnityEngine.Object, IntPtr>)dm.CreateDelegate(typeof(Action<UnityEngine.Object, IntPtr>));
        setter((UnityEngine.Object)target, pointer);
    }

    private static Dictionary<string, Company> InstallMoneyWorld(params (byte Id, string Guid, double Money)[] companies)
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
            if (c.Money != 0.0)
            {
                company.AddMoney(c.Money, BudgetItem.Other, false);
            }
            byId[c.Id] = company;
            byGuid[c.Guid] = company;
            if (first)
            {
                main = company;
                first = false;
            }
        }
        CompanyRegistry.LoadFrom(records, new List<PlayerBinding>(), "separate");
        var manager = (CompanyManager)RuntimeHelpers.GetUninitializedObject(typeof(CompanyManager));
        SetInstance(Field(typeof(CompanyManager), "_idToCompany"), manager, byId);
        SetInstance(Field(typeof(CompanyManager), "<CurrentCompany>k__BackingField"), manager, main);
        InjectStatic(Field(typeof(Manager<CompanyManager>), "<Current>k__BackingField"), manager);
        var inflation = (InflationManager)RuntimeHelpers.GetUninitializedObject(typeof(InflationManager));
        SetInstance(Field(typeof(InflationManager), "<ExpensesInflation>k__BackingField"), inflation, 1.0);
        SetInstance(Field(typeof(InflationManager), "<IncomeInflation>k__BackingField"), inflation, 1.0);
        InjectStatic(Field(typeof(LazyManager<InflationManager>), "_current"), inflation);
        return byGuid;
    }

    private static void CleanupWorld()
    {
        RestoreInjected();
        CompanyRegistry.LoadFrom(new List<CompanyRecord>(), new List<PlayerBinding>(), "coop");
        ContractRegistry.ResetForTest();
        ContractRegistry.NowProvider = () => 100.0;
        DepositClaims.Clear();
        CompanyRegions.LoadFrom(null);
        MpOpContext.EndOp();
        ModEntry.ReplayingJournal = false;
        EconomyIntents.Applying = false;
    }

    private static bool Replay(OpJournal.ReplayEntry entry, Action<NetMessage> handler)
    {
        var msg = MpJson.Deserialize<NetMessage>(entry.Json);
        if (msg == null)
        {
            return false;
        }
        ModEntry.ReplayingJournal = true;
        MpOpContext.BeginReplay(msg, entry);
        try
        {
            handler(msg);
            bool ok = !MpOpContext.RejectedThisOp && !MpOpContext.PartialApply;
            if (!ok)
            {
                Console.WriteLine($"  replay rejected: type={msg.Type} rejected={MpOpContext.RejectedThisOp} reason={MpOpContext.RejectReason ?? "<none>"} partial={MpOpContext.PartialApply} p={MpOpContext.PartialReason ?? "<none>"}");
            }
            return ok;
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

    private static NetMessage Payload(OpJournal.ReplayEntry entry)
    {
        return entry == null ? null : MpJson.Deserialize<NetMessage>(entry.Json);
    }

    private static string FindRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            if (Directory.Exists(Path.Combine(dir, "src", "VoxelTycoonMP"))
                && Directory.Exists(Path.Combine(dir, "patchtest")))
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir);
        }
        throw new InvalidOperationException("repo root not found from " + AppContext.BaseDirectory);
    }

    // Временный OpJournal без фонового писателя: пишем в temp-файл и читаем тем же
    // загрузчиком, что и краш-реплей (Seam как в ReplayActorTests).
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
            _path = Path.Combine(Path.GetTempPath(), "vtmp-hostjournal-" + Guid.NewGuid().ToString("N") + ".log");
            _oldRunning = (int)_runningField.GetValue(null);
            _oldPath = (string)_pathField.GetValue(null);
            _oldRetained = (long)_retainedField.GetValue(null);
            _oldFlushed = (long)_flushedField.GetValue(null);
            _oldPending = (long)_pendingField.GetValue(null);
            _oldGeneration = (int)_generationField.GetValue(null);
            var committed = (IList)_committedField.GetValue(null);
            foreach (object entry in committed)
            {
                _oldEntries.Add(entry);
            }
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
                foreach (object entry in _oldEntries)
                {
                    committed.Add(entry);
                }
                _runningField.SetValue(null, _oldRunning);
                _pathField.SetValue(null, _oldPath);
                _retainedField.SetValue(null, _oldRetained);
                _flushedField.SetValue(null, _oldFlushed);
                _pendingField.SetValue(null, _oldPending);
                _generationField.SetValue(null, _oldGeneration);
                OperationStreams.OnWorldStarted();
                MpOpContext.EndOp();
                ModEntry.ReplayingJournal = false;
                try
                {
                    if (File.Exists(_path))
                    {
                        File.Delete(_path);
                    }
                }
                catch (Exception)
                {
                }
            }
            catch (Exception)
            {
            }
        }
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

    // ================= 0. helper: запись и защиты от двойного журналирования =================

    private static void Helper_AppendAndGuards()
    {
        try
        {
            using var probe = new JournalProbe();
            using var net = new NetEnv(host: true, active: true);
            CompanyRegistry.LoadFrom(new List<CompanyRecord>
            {
                new CompanyRecord { Guid = MainGuid, CompanyId = 1, Name = "Main", IsMain = true }
            }, new List<PlayerBinding>(), "separate");

            long before = OperationStreams.WorldSeq;
            var msg = new NetMessage { Type = MsgType.LoanIntent, BuildPrice = 1.0, ResearchId = 3, CompanyId = 1 };
            MpOpContext.NoteJournalOpPrice(123.5);
            bool appended = HostLocalJournal.Append(msg, "unit");
            Check("helper: Append accepted on active host", appended
                && msg.OpSeq == before + 1 && msg.WorldSeq == before + 1
                && OperationStreams.WorldSeq == before + 1);

            var entries = probe.Flush();
            Check("helper: one journal entry with trusted HostLocal header",
                entries.Count == 1 && HeaderOk(entries[0], before + 1));
            Check("helper: E-03 op time/price recorded and metadata cleared after host-local append",
                entries.Count == 1 && Math.Abs(entries[0].TimeDays - 100.0) < 0.001
                && Math.Abs(entries[0].Price - 123.5) < 0.001
                && MpOpContext.JournalOpPriceOrNull == null);
            var round = Payload(entries.Count == 1 ? entries[0] : null);
            Check("helper: entry JSON round-trips payload + seq",
                round != null && round.Type == MsgType.LoanIntent && round.BuildPrice == 1.0
                && round.ResearchId == 3 && round.CompanyId == 1
                && round.OpSeq == before + 1 && round.WorldSeq == before + 1);

            // Активный клиент: действие уходит хосту интентом, не журналируется.
            net.Set(host: false, active: true);
            long guardSeq = OperationStreams.WorldSeq;
            bool clientAppend = HostLocalJournal.Append(new NetMessage { Type = MsgType.LoanIntent }, "client");
            Check("helper: active client is not eligible and writes nothing",
                !HostLocalJournal.Eligible && !clientAppend && OperationStreams.WorldSeq == guardSeq);

            // Краш-реплей не пишет в журнал повторно.
            net.Set(host: true, active: true);
            ModEntry.ReplayingJournal = true;
            bool replayAppend = HostLocalJournal.Append(new NetMessage { Type = MsgType.LoanIntent }, "replay");
            ModEntry.ReplayingJournal = false;
            Check("helper: replay is not eligible and writes nothing",
                !replayAppend && OperationStreams.WorldSeq == guardSeq);

            // Гостевой интент внутри открытой операции журналирует CompleteHostOperation.
            MpOpContext.BeginOp(77, 0, 0, "", 0);
            bool opAppend = HostLocalJournal.Append(new NetMessage { Type = MsgType.LoanIntent }, "op");
            MpOpContext.EndOp();
            Check("helper: open operation is not eligible and writes nothing",
                !opAppend && OperationStreams.WorldSeq == guardSeq);

            // Хост без активной сессии (соло/после выхода) не журналируется — как и
            // остальные host-local действия (постройки/пути/рельеф).
            net.Set(host: true, active: false);
            Check("helper: inactive session is not eligible", !HostLocalJournal.Eligible);

            var after = probe.Flush();
            Check("helper: guards appended no entries", after.Count == 1 && after[0].Seq == before + 1);
        }
        finally
        {
            ModEntry.ReplayingJournal = false;
            MpOpContext.EndOp();
            CleanupWorld();
        }
    }

    // ================= 1. займы (Borrow / Repay) =================

    private static void Loans_HostLocalJournalAndReplay()
    {
        try
        {
            using var probe = new JournalProbe();
            using var net = new NetEnv(host: true, active: true);
            var world = InstallMoneyWorld((1, MainGuid, 100000.0));
            var main = world[MainGuid];
            SetInstance(Field(typeof(Company), "<LoanCount>k__BackingField"), main, 0);
            SetInstance(Field(typeof(Company), "<LoanStep>k__BackingField"), main, 25000.0);
            SetInstance(Field(typeof(Company), "_maxLoanCount"), main, 10);

            long before = OperationStreams.WorldSeq;
            main.Borrow(2);
            // Harmony: Prefix вернул true → ваниль отработала → Postfix.
            InvokePatch("Company_Borrow_Patch", "Postfix", main, 2);
            var entries = probe.Flush();
            var borrowMsg = Payload(entries.Count == 1 ? entries[0] : null);
            Check("loan borrow: host-local Borrow writes LoanIntent/borrow entry",
                entries.Count == 1 && HeaderOk(entries[0], before + 1)
                && borrowMsg != null && borrowMsg.Type == MsgType.LoanIntent
                && borrowMsg.BuildPrice == 1.0 && borrowMsg.ResearchId == 2 && borrowMsg.CompanyId == 1);
            Check("loan borrow: live state applied (LoanCount=2, Money=150000)",
                main.LoanCount == 2 && main.Money == 150000.0);

            // Краш-реплей: состояние = сейв до займа, журнал — одна запись.
            net.Set(host: false, active: false);
            SetInstance(Field(typeof(Company), "<LoanCount>k__BackingField"), main, 0);
            SetInstance(Field(typeof(Company), "<Money>k__BackingField"), main, 100000.0);
            bool borrowOk = Replay(entries[0], m => InvokeStatic(typeof(ModEntry), "HandleLoanIntent", m, 0));
            Check("loan borrow: replay reproduces Borrow from save state",
                borrowOk && main.LoanCount == 2 && main.Money == 150000.0);

            // Возврат хостом: тот же путь с BuildPrice=0.
            net.Set(host: true, active: true);
            main.Repay(1);
            InvokePatch("Company_Repay_Patch", "Postfix", main, 1);
            var afterRepay = probe.Flush();
            var repayMsg = Payload(afterRepay.Count == 2 ? afterRepay[1] : null);
            Check("loan repay: host-local Repay writes LoanIntent/repay entry",
                afterRepay.Count == 2 && afterRepay[1].Seq == before + 2
                && repayMsg != null && repayMsg.Type == MsgType.LoanIntent
                && repayMsg.BuildPrice == 0.0 && repayMsg.ResearchId == 1 && repayMsg.CompanyId == 1);
            Check("loan repay: live state applied (LoanCount=1, Money=125000)",
                main.LoanCount == 1 && main.Money == 125000.0);

            net.Set(host: false, active: false);
            SetInstance(Field(typeof(Company), "<LoanCount>k__BackingField"), main, 2);
            SetInstance(Field(typeof(Company), "<Money>k__BackingField"), main, 150000.0);
            bool repayOk = Replay(afterRepay[1], m => InvokeStatic(typeof(ModEntry), "HandleLoanIntent", m, 0));
            Check("loan repay: replay reproduces Repay from pre-repay state",
                repayOk && main.LoanCount == 1 && main.Money == 125000.0);

            // Активный клиент пишет интент, а не журнал.
            net.Set(host: false, active: true);
            main.Borrow(1);
            InvokePatch("Company_Borrow_Patch", "Postfix", main, 1);
            var afterClient = probe.Flush();
            Check("loan: active client local path adds no journal entry", afterClient.Count == 2);

            // count<=0 — не действие, записи быть не должно.
            net.Set(host: true, active: true);
            InvokePatch("Company_Borrow_Patch", "Postfix", main, 0);
            InvokePatch("Company_Repay_Patch", "Postfix", main, 0);
            var afterZero = probe.Flush();
            Check("loan: zero/negative count adds no journal entry", afterZero.Count == 2);
        }
        finally
        {
            CleanupWorld();
        }
    }

    // ================= 2. HQ upgrade =================

    private static (Headquarters Hq, Company Main) MakeHeadquarters(Company main, int level, double value)
    {
        SetInstance(Field(typeof(Company), "<Value>k__BackingField"), main, value);
        var hq = (Headquarters)RuntimeHelpers.GetUninitializedObject(typeof(Headquarters));
        // UnityEngine.Object перегружает ==/!=: без ненулевого m_CachedPtr неинициализированный
        // HQ считается «уничтоженным», и HostLocalJournal-хук видит __instance == null.
        SetCachedPtr(hq, (IntPtr)1);
        SetInstance(Field(typeof(Headquarters), "_level"), hq, level);
        SetInstance(Field(typeof(Building), "_company"), hq, main);
        var shared = (HeadquarterSharedData)RuntimeHelpers.GetUninitializedObject(typeof(HeadquarterSharedData));
        SetInstance(Field(typeof(HeadquarterSharedData), "<LevelToLivery>k__BackingField"), shared,
            new Dictionary<int, BuildingLivery>());
        SetInstance(Field(typeof(Building), "_sharedData"), hq, shared);
        SetInstance(Field(typeof(Company), "<Headquarters>k__BackingField"), main, hq);
        return (hq, main);
    }

    private static int InvokeHqUpgradeAndPostfix(Headquarters hq)
    {
        var prefix = typeof(Headquarters_Upgrade_Patch).GetMethod("Prefix", StaticPrivate);
        var postfix = typeof(Headquarters_Upgrade_Patch).GetMethod("Postfix", StaticPrivate);
        if (prefix == null || postfix == null)
        {
            throw new InvalidOperationException("Headquarters_Upgrade_Patch Prefix/Postfix not found");
        }
        object[] prefixArgs = { hq, 0 };
        prefix.Invoke(null, prefixArgs);
        int state = (int)prefixArgs[1];
        hq.Upgrade();
        postfix.Invoke(null, new object[] { hq, state });
        return state;
    }

    private static void Headquarters_HostLocalJournalAndReplay()
    {
        try
        {
            using var probe = new JournalProbe();
            using var net = new NetEnv(host: true, active: true);
            var world = InstallMoneyWorld((1, MainGuid, 5000000.0));
            var main = world[MainGuid];
            var (hq, _) = MakeHeadquarters(main, 1, 4000000.0);

            long before = OperationStreams.WorldSeq;
            InvokeHqUpgradeAndPostfix(hq);
            var entries = probe.Flush();
            var msg = Payload(entries.Count == 1 ? entries[0] : null);
            Check("hq: host-local Upgrade writes HqUpgradeIntent entry",
                entries.Count == 1 && HeaderOk(entries[0], before + 1)
                && msg != null && msg.Type == MsgType.HqUpgradeIntent
                && msg.HqCompanyId == 1 && msg.CompanyId == 1);
            Check("hq: live Upgrade applied (Level 1 -> 2)", hq.Level == 2);

            // Реплей из сейва: уровень 1, стоимости хватает.
            net.Set(host: false, active: false);
            SetInstance(Field(typeof(Headquarters), "_level"), hq, 1);
            bool ok = Replay(entries[0], m => InvokeStatic(typeof(ModEntry), "HandleHqUpgradeIntent", m, 0));
            Check("hq: replay reproduces Upgrade from save state", ok && hq.Level == 2);

            var afterReplay = probe.Flush();
            Check("hq: replay adds no journal entry", afterReplay.Count == 1);

            // Неудачный Upgrade (CanUpgrade=false) не меняет Level и не журналируется.
            net.Set(host: true, active: true);
            SetInstance(Field(typeof(Headquarters), "_level"), hq, 1);
            SetInstance(Field(typeof(Company), "<Value>k__BackingField"), main, 0.0);
            InvokeHqUpgradeAndPostfix(hq);
            var afterNoop = probe.Flush();
            Check("hq: rejected Upgrade (CanUpgrade=false) writes nothing",
                hq.Level == 1 && afterNoop.Count == 1);
        }
        finally
        {
            CleanupWorld();
        }
    }

    // ================= 3. контракты (sign / renew / terminate) =================

    private static void Contracts_HostLocalJournalAndReplay()
    {
        try
        {
            using var probe = new JournalProbe();
            using var net = new NetEnv(host: true, active: true);
            var world = InstallMoneyWorld((1, MainGuid, 1000000.0), (2, CustomerGuid, 0.0));
            var main = world[MainGuid];
            var customer = world[CustomerGuid];

            double clock = 100.0;
            ContractRegistry.ResetForTest();
            ContractRegistry.NowProvider = () => clock;
            ContractRegistry.OnDelivery(MainGuid, CustomerGuid, ContractItemId, 2.0, 1f);

            long before = OperationStreams.WorldSeq;
            ContractSync.Request(ContractSync.ActionSign, 0, ContractItemId, CustomerGuid);
            var entries = probe.Flush();
            var signMsg = Payload(entries.Count == 1 ? entries[0] : null);
            Check("contract sign: host-local Request writes ContractIntent/sign entry",
                entries.Count == 1 && HeaderOk(entries[0], before + 1)
                && signMsg != null && signMsg.Type == MsgType.ContractIntent
                && signMsg.ContractAction == ContractSync.ActionSign
                && signMsg.ContractItemId == ContractItemId
                && signMsg.ContractCustomerGuid == CustomerGuid
                && signMsg.ContractActorGuid == MainGuid);
            var liveContract = ContractRegistry.ActiveFor(CustomerGuid, ContractItemId);
            Check("contract sign: live contract signed for main company",
                liveContract != null && liveContract.SupplierGuid == MainGuid
                && liveContract.SignedAt == 100.0 && liveContract.ExpiresAt == 160.0);

            // Реплей подписи из сейва (пустой реестр, доставка уже была).
            ContractRegistry.ResetForTest();
            ContractRegistry.NowProvider = () => clock;
            ContractRegistry.OnDelivery(MainGuid, CustomerGuid, ContractItemId, 2.0, 1f);
            net.Set(host: false, active: false);
            bool signOk = Replay(entries[0], m => ContractSync.ApplyIntent(m));
            var replayedContract = ContractRegistry.ActiveFor(CustomerGuid, ContractItemId);
            Check("contract sign: replay recreates contract with same parties/terms",
                signOk && replayedContract != null && replayedContract.SupplierGuid == MainGuid
                && replayedContract.SignedAt == 100.0 && replayedContract.ExpiresAt == 160.0);

            // Продление хостом (satisfaction 70 >= 60).
            net.Set(host: true, active: true);
            clock = 150.0;
            replayedContract.Satisfaction = 70f;
            ContractSync.Request(ContractSync.ActionRenew, replayedContract.Id, 0, null);
            entries = probe.Flush();
            var renewMsg = Payload(entries.Count == 2 ? entries[1] : null);
            Check("contract renew: host-local Request writes ContractIntent/renew entry",
                entries.Count == 2 && entries[1].Seq == before + 2
                && renewMsg != null && renewMsg.Type == MsgType.ContractIntent
                && renewMsg.ContractAction == ContractSync.ActionRenew
                && renewMsg.ContractId == replayedContract.Id);
            Check("contract renew: live expiry extended 160 -> 210", replayedContract.ExpiresAt == 210.0);

            net.Set(host: false, active: false);
            clock = 150.0;
            replayedContract.ExpiresAt = 160.0;
            replayedContract.Satisfaction = 70f;
            bool renewOk = Replay(entries[1], m => ContractSync.ApplyIntent(m));
            Check("contract renew: replay extends expiry to 210", renewOk && replayedContract.ExpiresAt == 210.0);

            // Расторжение хостом: неустойка 500000 (инфляция 1.0) платится заказчику.
            net.Set(host: true, active: true);
            clock = 160.0;
            double mainBefore = main.Money;
            double customerBefore = customer.Money;
            ContractSync.Request(ContractSync.ActionTerminate, replayedContract.Id, 0, null);
            entries = probe.Flush();
            var termMsg = Payload(entries.Count == 3 ? entries[2] : null);
            Check("contract terminate: host-local Request writes ContractIntent/terminate entry",
                entries.Count == 3 && entries[2].Seq == before + 3
                && termMsg != null && termMsg.Type == MsgType.ContractIntent
                && termMsg.ContractAction == ContractSync.ActionTerminate
                && termMsg.ContractId == replayedContract.Id);
            Check("contract terminate: live ended manual with penalty 500000 paid to customer",
                !replayedContract.Active && replayedContract.EndReason == "manual"
                && main.Money == mainBefore - 500000.0 && customer.Money == customerBefore + 500000.0);

            net.Set(host: false, active: false);
            clock = 160.0;
            replayedContract.Active = true;
            replayedContract.EndReason = null;
            replayedContract.EndedAt = 0.0;
            SetInstance(Field(typeof(Company), "<Money>k__BackingField"), main, mainBefore);
            SetInstance(Field(typeof(Company), "<Money>k__BackingField"), customer, customerBefore);
            bool termOk = Replay(entries[2], m => ContractSync.ApplyIntent(m));
            Check("contract terminate: replay ends contract and transfers penalty",
                termOk && !replayedContract.Active && replayedContract.EndReason == "manual"
                && main.Money == mainBefore - 500000.0 && customer.Money == customerBefore + 500000.0);

            // Неудачное действие в Request не журналируется (reason != null → Append не
            // вызывается) и не двигает WorldSeq; сам путь отказа в headless не зовём:
            // он показывает тост через MpStrings/Localization (Unity ECall).
            Check("SOURCE: ContractSync journals only successful action (reason == null)",
                File.ReadAllText(Path.Combine(FindRoot(), "src", "VoxelTycoonMP", "Contracts", "ContractSync.cs"))
                    .Contains("if (reason == null && HostLocalJournal.Eligible)"));
        }
        finally
        {
            CleanupWorld();
        }
    }

    // ================= 4. городской фонд (City Fund / Store Fund) =================

    private static void CityFund_HostLocalJournal()
    {
        try
        {
            using var probe = new JournalProbe();
            using var net = new NetEnv(host: true, active: true);
            InstallMoneyWorld((1, MainGuid, 2000000.0));

            var city = (City)RuntimeHelpers.GetUninitializedObject(typeof(City));
            SetInstance(Field(typeof(City), "<Id>k__BackingField"), city, 7);
            var card = (CityWindowOverviewTabGrowthCard)RuntimeHelpers.GetUninitializedObject(typeof(CityWindowOverviewTabGrowthCard));
            SetInstance(Field(typeof(CityWindowOverviewTabCard), "<City>k__BackingField"), card, city);

            long before = OperationStreams.WorldSeq;
            InvokePatch("CityWindowOverviewTabGrowthCard_Fund_Patch", "Postfix", card);
            var entries = probe.Flush();
            var cityMsg = Payload(entries.Count == 1 ? entries[0] : null);
            Check("city fund: host-local Fund writes CityFundIntent (city) entry",
                entries.Count == 1 && HeaderOk(entries[0], before + 1)
                && cityMsg != null && cityMsg.Type == MsgType.CityFundIntent
                && cityMsg.CityId == 7 && cityMsg.DemandItemId == 0 && cityMsg.CompanyId == 1);

            // Store Fund: тот же CityFundIntent, но с DemandItemId спроса.
            var demand = (CityDemand)RuntimeHelpers.GetUninitializedObject(typeof(CityDemand));
            SetInstance(Field(typeof(CityDemand), "<City>k__BackingField"), demand, city);
            SetInstance(Field(typeof(CityDemand), "_recipe"), demand,
                new CityStoreSpawnInfo { Item = new Item { AssetId = 42 } });
            var footer = (StoreWindowOverviewTabFooter)RuntimeHelpers.GetUninitializedObject(typeof(StoreWindowOverviewTabFooter));
            SetInstance(Field(typeof(StoreWindowOverviewTabFooter), "_demand"), footer, demand);

            InvokePatch("StoreWindowOverviewTabFooter_DoAction_Patch", "Postfix", footer);
            entries = probe.Flush();
            var storeMsg = Payload(entries.Count == 2 ? entries[1] : null);
            Check("city fund: host-local Store DoAction writes CityFundIntent (demand) entry",
                entries.Count == 2 && entries[1].Seq == before + 2
                && storeMsg != null && storeMsg.Type == MsgType.CityFundIntent
                && storeMsg.CityId == 7 && storeMsg.DemandItemId == 42 && storeMsg.CompanyId == 1);

            // Активный клиент: UI-патч вернул false, Postfix обязан молчать.
            net.Set(host: false, active: true);
            long guardSeq = OperationStreams.WorldSeq;
            InvokePatch("CityWindowOverviewTabGrowthCard_Fund_Patch", "Postfix", card);
            InvokePatch("StoreWindowOverviewTabFooter_DoAction_Patch", "Postfix", footer);
            entries = probe.Flush();
            Check("city fund: active client paths write nothing",
                entries.Count == 2 && OperationStreams.WorldSeq == guardSeq);
        }
        finally
        {
            CleanupWorld();
        }
    }

    // ================= 5. место на месторождении =================

    private static void DepositSlot_HostLocalJournalAndReplay()
    {
        try
        {
            using var probe = new JournalProbe();
            using var net = new NetEnv(host: true, active: true);
            var world = InstallMoneyWorld((1, MainGuid, 1000000.0));
            var main = world[MainGuid];
            ContractRegistry.ResetForTest();
            ContractRegistry.NowProvider = () => 10.0;
            DepositClaims.Clear();

            var deposit = (Deposit)RuntimeHelpers.GetUninitializedObject(typeof(Deposit));
            deposit.Id = 5;
            var deposits = (DepositManager)RuntimeHelpers.GetUninitializedObject(typeof(DepositManager));
            SetInstance(Field(typeof(DepositManager), "_deposits"), deposits, new List<Deposit> { deposit });
            InjectStatic(Field(typeof(Manager<DepositManager>), "<Current>k__BackingField"), deposits);

            long before = OperationStreams.WorldSeq;
            EconomyIntents.PurchaseDepositSlot(5);
            var entries = probe.Flush();
            var msg = Payload(entries.Count == 1 ? entries[0] : null);
            Check("deposit slot: host-local purchase writes DepositSlotIntent entry",
                entries.Count == 1 && HeaderOk(entries[0], before + 1)
                && msg != null && msg.Type == MsgType.DepositSlotIntent
                && msg.DepositSlotDepositId == 5 && msg.CompanyId == 1);
            Check("deposit slot: live purchase charged 500000 and recorded purchase",
                main.Money == 500000.0 && DepositClaims.PurchasesOf(5, MainGuid) == 1);

            // Краш-реплей: сейв без покупки (деньги и DepositClaims как до действия).
            net.Set(host: false, active: false);
            DepositClaims.Clear();
            SetInstance(Field(typeof(Company), "<Money>k__BackingField"), main, 1000000.0);
            bool ok = Replay(entries[0], m => EconomyIntents.Handle(m));
            Check("deposit slot: replay reproduces purchase and charge",
                ok && main.Money == 500000.0 && DepositClaims.PurchasesOf(5, MainGuid) == 1);

            var afterReplay = probe.Flush();
            Check("deposit slot: replay adds no journal entry", afterReplay.Count == 1);

            // Вторая покупка после реплея получает следующий seq и цену 1M.
            net.Set(host: true, active: true);
            SetInstance(Field(typeof(Company), "<Money>k__BackingField"), main, 2000000.0);
            EconomyIntents.PurchaseDepositSlot(5);
            var afterSecond = probe.Flush();
            Check("deposit slot: second host-local purchase gets next seq",
                afterSecond.Count == 2 && afterSecond[1].Seq == before + 2
                && main.Money == 1000000.0 && DepositClaims.PurchasesOf(5, MainGuid) == 2);
        }
        finally
        {
            CleanupWorld();
        }
    }

    // ================= 6. исследование в лаборатории =================

    private static void LabResearch_HostLocalJournalAndReplay()
    {
        try
        {
            using var probe = new JournalProbe();
            using var net = new NetEnv(host: true, active: true);
            InstallMoneyWorld((1, MainGuid, 1000000.0));

            var oldResearch = new Research { AssetId = 111 };
            var newResearch = new Research { AssetId = 777 };
            var lab = (Lab)RuntimeHelpers.GetUninitializedObject(typeof(Lab));
            SetInstance(Field(typeof(Lab), "_itemToRequiredCount"), lab, new Dictionary<Item, int>());
            SetInstance(Field(typeof(Lab), "_research"), lab, oldResearch);
            SetCachedPtr(lab, (IntPtr)1);
            var shared = (LabSharedData)RuntimeHelpers.GetUninitializedObject(typeof(LabSharedData));
            SetInstance(Field(typeof(BuildingSharedData), "<AssetId>k__BackingField"), shared, 4242);
            SetInstance(Field(typeof(Building), "_sharedData"), lab, shared);
            SetInstance(Field(typeof(Building), "<Position>k__BackingField"), lab, new Xyz(11, 5, 33));
            SetInstance(Field(typeof(Building), "_rotation"), lab, (BuildingRotation)2);

            var buildings = (BuildingManager)RuntimeHelpers.GetUninitializedObject(typeof(BuildingManager));
            var buildingList = new UniqueList<Building>();
            buildingList.Add(lab);
            SetInstance(Field(typeof(BuildingManager), "_buildings"), buildings, buildingList);
            InjectStatic(Field(typeof(LazyManager<BuildingManager>), "_current"), buildings);

            var researches = (ResearchManager)RuntimeHelpers.GetUninitializedObject(typeof(ResearchManager));
            SetInstance(Field(typeof(ResearchManager), "_researches"), researches, new List<Research> { newResearch });
            InjectStatic(Field(typeof(LazyManager<ResearchManager>), "_current"), researches);

            long before = OperationStreams.WorldSeq;
            // Ванильный сеттер (Research != oldResearch) + Postfix, как после Prefix=true.
            lab.Research = newResearch;
            InvokePatch("Lab_SetResearch_Patch", "Postfix", lab, newResearch, oldResearch);
            var entries = probe.Flush();
            var msg = Payload(entries.Count == 1 ? entries[0] : null);
            Check("lab: host-local research writes LabResearchIntent entry",
                entries.Count == 1 && HeaderOk(entries[0], before + 1)
                && msg != null && msg.Type == MsgType.LabResearchIntent
                && msg.ResearchId == 777 && msg.LabRef != null
                && msg.LabRef.AssetId == 4242 && msg.LabRef.X == 11 && msg.LabRef.Y == 5 && msg.LabRef.Z == 33
                && msg.LabRef.Rotation == 2);
            Check("lab: live setter applied new research", lab.Research == newResearch);

            // Краш-реплей: в сейве старое исследование.
            net.Set(host: false, active: false);
            SetInstance(Field(typeof(Lab), "_research"), lab, oldResearch);
            bool ok = Replay(entries[0], m => EconomyIntents.Handle(m));
            Check("lab: replay reproduces research selection",
                ok && lab.Research == newResearch && lab.Research.AssetId == 777);

            var afterReplay = probe.Flush();
            Check("lab: replay adds no journal entry", afterReplay.Count == 1);

            // Повторный выбор того же исследования (no-op) запись не добавляет.
            net.Set(host: true, active: true);
            InvokePatch("Lab_SetResearch_Patch", "Postfix", lab, newResearch, newResearch);
            var afterNoop = probe.Flush();
            Check("lab: no-op research assignment writes nothing", afterNoop.Count == 1);
        }
        finally
        {
            CleanupWorld();
        }
    }

    // ================= 7. открытие региона =================

    private static void RegionUnlock_HostLocalJournal()
    {
        try
        {
            using var probe = new JournalProbe();
            using var net = new NetEnv(host: true, active: true);
            InstallMoneyWorld((1, MainGuid, 1000000.0));
            CompanyRegions.LoadFrom(null);

            Region MakeRegion(int id)
            {
                var region = (Region)RuntimeHelpers.GetUninitializedObject(typeof(Region));
                SetInstance(Field(typeof(Region), "<Id>k__BackingField"), region, id);
                return region;
            }

            long before = OperationStreams.WorldSeq;
            InvokePatch("RegionManager_UnlockRegion_Patch", "Postfix", MakeRegion(12));
            var entries = probe.Flush();
            var msg = Payload(entries.Count == 1 ? entries[0] : null);
            Check("region: host-local UnlockRegion writes RegionUnlockIntent entry",
                entries.Count == 1 && HeaderOk(entries[0], before + 1)
                && msg != null && msg.Type == MsgType.RegionUnlockIntent
                && msg.RegionId == 12 && msg.CompanyId == 1);
            Check("region: host-local unlock grants license even with no clients",
                CompanyRegions.HasLicense(MainGuid, 12));

            // Применение гостевого интента и реплей идут под Applying — Postfix молчит.
            EconomyIntents.Applying = true;
            InvokePatch("RegionManager_UnlockRegion_Patch", "Postfix", MakeRegion(13));
            EconomyIntents.Applying = false;
            ModEntry.ReplayingJournal = true;
            InvokePatch("RegionManager_UnlockRegion_Patch", "Postfix", MakeRegion(14));
            ModEntry.ReplayingJournal = false;
            entries = probe.Flush();
            Check("region: Applying/replay paths write nothing and grant nothing",
                entries.Count == 1 && !CompanyRegions.HasLicense(MainGuid, 13)
                && !CompanyRegions.HasLicense(MainGuid, 14));

            // Активный клиент не открывает регион локально.
            net.Set(host: false, active: true);
            long guardSeq = OperationStreams.WorldSeq;
            InvokePatch("RegionManager_UnlockRegion_Patch", "Postfix", MakeRegion(15));
            entries = probe.Flush();
            Check("region: active client Postfix writes nothing",
                entries.Count == 1 && OperationStreams.WorldSeq == guardSeq
                && !CompanyRegions.HasLicense(MainGuid, 15));
        }
        finally
        {
            CleanupWorld();
        }
    }

    // ================= 8. исходники: все заявленные пути подключены =================

    private static void SourceGuards()
    {
        string root = FindRoot();
        string Read(string relative) => File.ReadAllText(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));

        string helper = Read("src/VoxelTycoonMP/Core/Journal/HostLocalJournal.cs");
        Check("SOURCE: unified helper bumps WorldSeq and appends with trusted HostLocal actor",
            helper.Contains("OperationStreams.BumpWorldSeq()")
            && helper.Contains("OpJournal.Append(seq, MpJson.Serialize(message)")
            && helper.Contains("hostLocal: true")
            && helper.Contains("ModEntry.ReplayingJournal")
            && helper.Contains("MpOpContext.CurrentOpSeq != 0")
            && helper.Contains("net.IsActive && net.IsHost"));

        string borrow = Read("src/VoxelTycoonMP.Patches/Economy/Company/Company_Borrow_Patch.cs");
        string repay = Read("src/VoxelTycoonMP.Patches/Economy/Company/Company_Repay_Patch.cs");
        Check("SOURCE: Borrow/Repay Postfixes journal host-local LoanIntent",
            borrow.Contains("Postfix(Company __instance, int count)")
            && borrow.Contains("HostLocalJournal.Eligible") && borrow.Contains("HostLocalJournal.Append")
            && borrow.Contains("MsgType.LoanIntent") && borrow.Contains("BuildPrice = 1.0")
            && repay.Contains("Postfix(Company __instance, int count)")
            && repay.Contains("HostLocalJournal.Eligible") && repay.Contains("HostLocalJournal.Append")
            && repay.Contains("MsgType.LoanIntent") && repay.Contains("BuildPrice = 0.0"));

        string hq = Read("src/VoxelTycoonMP.Patches/Economy/Company/Headquarters_Upgrade_Patch.cs");
        string modEntry = Read("src/VoxelTycoonMP/ModEntry/ModEntry.cs");
        Check("SOURCE: HQ host-local Upgrade is patched, journaled and registered",
            hq.Contains("[HarmonyPatch(typeof(Headquarters), \"Upgrade\")]")
            && hq.Contains("HostLocalJournal.Eligible") && hq.Contains("HostLocalJournal.Append")
            && hq.Contains("MsgType.HqUpgradeIntent")
            && modEntry.Contains("typeof(Headquarters_Upgrade_Patch)"));

        string contracts = Read("src/VoxelTycoonMP/Contracts/ContractSync.cs");
        Check("SOURCE: ContractSync.Request journals successful host-local contract actions",
            contracts.Contains("string reason = Execute(")
            && contracts.Contains("if (reason == null && HostLocalJournal.Eligible)")
            && contracts.Contains("HostLocalJournal.Append(new NetMessage")
            && contracts.Contains("MsgType.ContractIntent")
            && contracts.Contains("ContractAction = action")
            && contracts.Contains("ContractCustomerGuid = customerGuid"));

        string growth = Read("src/VoxelTycoonMP.Patches/Windows/Cities/CityWindowOverviewTabGrowthCard_Fund_Patch.cs");
        string store = Read("src/VoxelTycoonMP.Patches/Windows/Storage/StoreWindowOverviewTabFooter_DoAction_Patch.cs");
        Check("SOURCE: City Fund and Store Fund Postfixes journal CityFundIntent",
            growth.Contains("Postfix(CityWindowOverviewTabGrowthCard __instance)")
            && growth.Contains("HostLocalJournal.Eligible") && growth.Contains("HostLocalJournal.Append")
            && growth.Contains("MsgType.CityFundIntent") && growth.Contains("CityId = CityIdMap.ToHost(city.Id)")
            && growth.Contains("DemandItemId = 0")
            && store.Contains("Postfix(StoreWindowOverviewTabFooter __instance)")
            && store.Contains("HostLocalJournal.Eligible") && store.Contains("HostLocalJournal.Append")
            && store.Contains("MsgType.CityFundIntent")
            && store.Contains("CityId = CityIdMap.ToHost(demand.City.Id)")
            && store.Contains("DemandItemId = demand.Item.AssetId"));

        string economy = Read("src/VoxelTycoonMP/Economy/EconomyIntents.cs");
        Check("SOURCE: host-local deposit slot purchase journals DepositSlotIntent",
            economy.Contains("if (!rejectViaContext && HostLocalJournal.Eligible)")
            && economy.Contains("HostLocalJournal.Append(new NetMessage")
            && economy.Contains("MsgType.DepositSlotIntent")
            && economy.Contains("DepositSlotDepositId = depositId")
            && economy.Contains("\"deposit slot\")"));

        string lab = Read("src/VoxelTycoonMP.Patches/Economy/Research/Lab_SetResearch_Patch.cs");
        Check("SOURCE: host-local lab research selection journals LabResearchIntent",
            lab.Contains("bool hostLocal = HostLocalJournal.Eligible;")
            && lab.Contains("if (hostLocal)")
            && lab.Contains("HostLocalJournal.Append(new NetMessage")
            && lab.Contains("MsgType.LabResearchIntent")
            && lab.Contains("ResearchId = value?.AssetId ?? 0"));

        string region = Read("src/VoxelTycoonMP.Patches/Economy/Regions/RegionManager_UnlockRegion_Patch.cs");
        Check("SOURCE: host-local region unlock journals RegionUnlockIntent",
            region.Contains("if (!HostLocalJournal.Eligible)")
            && region.Contains("HostLocalJournal.Append(new NetMessage")
            && region.Contains("MsgType.RegionUnlockIntent")
            && region.Contains("RegionId = region.Id"));

        // Реплей каждого типа идёт штатным обработчиком интента; тип в таблице ToHost/Both.
        string classification = Read("src/VoxelTycoonMP.Net/Protocol/MessageClassification.cs");
        string handlers = Read("src/VoxelTycoonMP/ModEntry/ModEntry.Handlers.Economy.cs");
        Check("SOURCE: replayable message types stay in the protocol classification",
            classification.Contains("[MsgType.ContractIntent]")
            && classification.Contains("[MsgType.LoanIntent]")
            && classification.Contains("[MsgType.CityFundIntent]")
            && classification.Contains("[MsgType.HqUpgradeIntent]")
            && classification.Contains("[MsgType.DepositSlotIntent]")
            && classification.Contains("[MsgType.LabResearchIntent]")
            && classification.Contains("[MsgType.RegionUnlockIntent]")
            && handlers.Contains("HandleCase_CityFundIntent")
            && handlers.Contains("HandleCase_HqUpgradeIntent")
            && handlers.Contains("HandleCase_LoanIntent")
            && handlers.Contains("HandleCase_EconomyIntent"));
    }
}
