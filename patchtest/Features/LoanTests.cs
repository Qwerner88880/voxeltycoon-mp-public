using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using VoxelTycoon;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// E-02: займы. Двойной клик «Вернуть заём» / два игрока в coop не должны
// уводить LoanCount в минус; клиент обязан принимать отрицательный LoanCount
// от хоста (хост — источник истины), а не залипать со старым значением.
// Детерминированно, без Unity: подставные CompanyManager/InflationManager.
internal static partial class LoanTests
{

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly List<(FieldInfo Field, object Previous)> _injected = new();

    private static readonly MethodInfo HandleLoanIntentMethod =
        typeof(MoneyIntents).GetMethod("HandleLoanIntent", BindingFlags.Static | BindingFlags.NonPublic);

    private static long _nextOpSeq = 7000;

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("== LOAN (E-02) ==");
        MpOpContext.EndOp();
        EconomyRouter.Clear();
        try
        {
            Guard("rules", RulesMatrix);
            Guard("host", HostLoanIntents);
            Guard("loan-fault", LoanFaultIsNotARefusal);
            Guard("moneysync", MoneySyncNegativeLoanCount);
        }
        finally
        {
            MpOpContext.EndOp();
            EconomyRouter.Clear();
        }
        Console.WriteLine(_failed == 0 ? "LOAN: ALL OK" : $"LOAN: {_failed} FAILED");
        return _failed == 0 ? 0 : 1;
    }

    // Сьют не должен обрываться на первом неожиданном исключении: печатаем его как FAIL
    // и всё равно чистим подставные статики/компании.
    private static void Guard(string name, Action body)
    {
        NetSession savedNet = ModEntry.Net;
        bool savedReplay = ModEntry.ReplayingJournal;
        ModEntry.Net = null;
        ModEntry.ReplayingJournal = false;
        try
        {
            body();
        }
        catch (Exception ex)
        {
            Console.WriteLine("SUITE-EXCEPTION " + name + ": " + ex);
            Check(name + " (сьют не бросил неожиданное исключение)", false);
        }
        finally
        {
            try
            {
                CleanupWorld();
            }
            catch (Exception ex)
            {
                Console.WriteLine("cleanup: " + ex.Message);
            }
            ModEntry.Net = savedNet;
            ModEntry.ReplayingJournal = savedReplay;
        }
    }

    private static FieldInfo Field(Type type, string name)
    {
        var field = type.GetField(name, Any);
        if (field == null)
        {
            throw new InvalidOperationException($"Field {type.FullName}.{name} not found");
        }
        return field;
    }

    // Static-поля подменяем DynamicMethod'ом (stsfld), а не FieldInfo.SetValue: SetValue
    // дёргает статический конструктор объявляющего/типового аргумента, а у CompanyManager
    // cctor делает Shader.PropertyToID(...) -> ECall SecurityException в plain dotnet.
    private static void SetStaticField(FieldInfo field, object value)
    {
        var dm = new DynamicMethod("LoanTestSetStatic", typeof(void), new[] { typeof(object) },
            typeof(LoanTests).Module, skipVisibility: true);
        var il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, field.DeclaringType);
        il.Emit(OpCodes.Stsfld, field);
        il.Emit(OpCodes.Ret);
        ((Action<object>)dm.CreateDelegate(typeof(Action<object>)))(value);
    }

    private static void SetInstanceField(FieldInfo field, object target, object value)
    {
        var dm = new DynamicMethod("LoanTestSetInstance", typeof(void), new[] { typeof(object), typeof(object) },
            typeof(LoanTests).Module, skipVisibility: true);
        var il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, field.DeclaringType);
        il.Emit(OpCodes.Ldarg_1);
        // для value-типов (double ExpensesInflation) castclass не разворачивает box
        il.Emit(field.FieldType.IsValueType ? OpCodes.Unbox_Any : OpCodes.Castclass, field.FieldType);
        il.Emit(OpCodes.Stfld, field);
        il.Emit(OpCodes.Ret);
        ((Action<object, object>)dm.CreateDelegate(typeof(Action<object, object>)))(target, value);
    }

    private static void Inject(FieldInfo field, object value)
    {
        _injected.Add((field, null));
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

    // CompanyRegistry ("coop") + Manager<CompanyManager>.Current с _idToCompany +
    // LazyManager<InflationManager>.Current с ExpensesInflation. Company — обычный new Company()
    // (конструктор пустой, поля/бэкинг-поля managed); CompanyManager/InflationManager — только
    // GetUninitializedObject, чтобы не запускать Unity-конструкторы Manager/LazyManager.
    private static Company InstallWorld(byte id, string guid, double money, int loanCount, int maxLoanCount, double loanStep = 25000.0)
    {
        CompanyRegistry.LoadFrom(new List<CompanyRecord>
        {
            new CompanyRecord { Guid = guid, CompanyId = id, Name = guid, IsMain = true }
        }, new List<PlayerBinding>(), "coop");

        var company = new Company();
        company.Id = id;
        Field(typeof(Company), "<Money>k__BackingField").SetValue(company, money);
        Field(typeof(Company), "<LoanCount>k__BackingField").SetValue(company, loanCount);
        Field(typeof(Company), "<LoanStep>k__BackingField").SetValue(company, loanStep);
        Field(typeof(Company), "_maxLoanCount").SetValue(company, maxLoanCount);

        var byId = new Dictionary<byte, Company> { [id] = company };
        var manager = (CompanyManager)RuntimeHelpers.GetUninitializedObject(typeof(CompanyManager));
        SetInstanceField(Field(typeof(CompanyManager), "_idToCompany"), manager, byId);
        Inject(Field(typeof(Manager<CompanyManager>), "<Current>k__BackingField"), manager);

        var inflationManager = (InflationManager)RuntimeHelpers.GetUninitializedObject(typeof(InflationManager));
        SetInstanceField(Field(typeof(InflationManager), "<ExpensesInflation>k__BackingField"), inflationManager, 1.0);
        Inject(Field(typeof(LazyManager<InflationManager>), "_current"), inflationManager);
        return company;
    }

    private static void CleanupWorld()
    {
        RestoreInjected();
        MpOpContext.EndOp();
        EconomyRouter.Clear();
        CompanyRegistry.LoadFrom(new List<CompanyRecord>(), new List<PlayerBinding>(), "coop");
    }

    // Полный хостовый путь HandleLoanIntent: актор — MainRecord (coop), distinct OpSeq
    // на каждый интент (как у реальных нажатий), без Net (MoneySync.FlushMoneySync no-op).
    private static (bool Rejected, string Reason) ApplyLoan(bool borrow, int count, byte companyId)
    {
        MpOpContext.BeginApply();
        MpOpContext.CurrentOpSeq = ++_nextOpSeq;
        MpOpContext.ActorPlayerId = 42;
        MpOpContext.ActorPeerKey = 0;
        try
        {
            var msg = new NetMessage
            {
                Type = MsgType.LoanIntent,
                BuildPrice = borrow ? 1 : 0,
                ResearchId = count,
                CompanyId = companyId
            };
            HandleLoanIntentMethod.Invoke(null, new object[] { msg, 0 });
            return (MpOpContext.RejectedThisOp, MpOpContext.RejectReason);
        }
        finally
        {
            MpOpContext.EndOp();
        }
    }

    // Игра упала между долгом и деньгами: гостю нельзя ответить простым отказом, долг уже изменён
    private static void LoanFaultIsNotARefusal()
    {
        var company = InstallWorld(3, "sup", money: 50000.0, loanCount: 1, maxLoanCount: 10);
        var budgetChanged = Field(typeof(Company), "BudgetChanged");
        budgetChanged.SetValue(company, (Action<double, BudgetItem>)((_, _) => throw new InvalidOperationException("fault injection: budget")));
        MutationJournal.Reset();
        MutationJournal.Open();
        MpOpContext.BeginApply();
        MpOpContext.CurrentOpSeq = ++_nextOpSeq;
        MpOpContext.ActorPlayerId = 42;
        try
        {
            HandleLoanIntentMethod.Invoke(null, new object[] { new NetMessage { Type = MsgType.LoanIntent, BuildPrice = 1, ResearchId = 2, CompanyId = 3 }, 0 });
            bool rejected = MpOpContext.RejectedThisOp;
            var result = MpOpContext.ResolveResult(true);
            Check("host: a loan broken halfway is a failure the host cannot undo, not a refusal",
                company.LoanCount == 3 && !rejected && result == ApplyResult.Failed && !MutationJournal.Rollback(), $"rejected={rejected} result={result}");
        }
        finally
        {
            MpOpContext.EndOp();
            MutationJournal.Close();
        }
    }

    // ================= B. Хостовый HandleLoanIntent =================

    private static void HostLoanIntents()
    {
        Check("host: private HandleLoanIntent найден", HandleLoanIntentMethod != null);

        // Сценарий аудита E-02: Money=50000, LoanCount=1, LoanStep=25000.
        // Ваниль пропускала второй возврат (CanRepay смотрит только на деньги) -> -1.
        var company = InstallWorld(3, "sup", money: 50000.0, loanCount: 1, maxLoanCount: 10);
        var r = ApplyLoan(borrow: false, count: 1, companyId: 3);
        Check("host: Repay(1) при LoanCount=1 -> LoanCount=0, Money=25000 (норма не сломана)",
            !r.Rejected && company.LoanCount == 0 && Math.Abs(company.Money - 25000.0) < 0.001,
            $"rejected={r.Rejected}/{r.Reason ?? "<null>"} loan={company.LoanCount} money={company.Money}");

        r = ApplyLoan(borrow: false, count: 1, companyId: 3);
        Check("host: второй Repay(1) при LoanCount=0 (деньги ещё позволяют) -> Reject loan_limit_reached, LoanCount=0 не -1, Money=25000",
            r.Rejected && r.Reason == "loan_limit_reached" && company.LoanCount == 0 && Math.Abs(company.Money - 25000.0) < 0.001,
            $"rejected={r.Rejected}/{r.Reason ?? "<null>"} loan={company.LoanCount} money={company.Money}");

        r = ApplyLoan(borrow: true, count: 11, companyId: 3);
        Check("host: Borrow(11) при Max=10 -> Reject loan_limit_reached, состояние не меняется",
            r.Rejected && r.Reason == "loan_limit_reached" && company.LoanCount == 0 && Math.Abs(company.Money - 25000.0) < 0.001,
            $"rejected={r.Rejected}/{r.Reason ?? "<null>"} loan={company.LoanCount} money={company.Money}");

        r = ApplyLoan(borrow: true, count: 10, companyId: 3);
        Check("host: Borrow(10) при LoanCount=0/Max=10 -> LoanCount=10, Money=275000 (лимит не сломан)",
            !r.Rejected && company.LoanCount == 10 && Math.Abs(company.Money - 275000.0) < 0.001,
            $"rejected={r.Rejected}/{r.Reason ?? "<null>"} loan={company.LoanCount} money={company.Money}");

        r = ApplyLoan(borrow: true, count: 1, companyId: 3);
        Check("host: Borrow(1) на максимуме -> Reject, LoanCount=10 не 11",
            r.Rejected && r.Reason == "loan_limit_reached" && company.LoanCount == 10,
            $"rejected={r.Rejected}/{r.Reason ?? "<null>"} loan={company.LoanCount}");
        CleanupWorld();

        // Нормальный цикл: 0/0 -> Borrow(3) -> Repay(2) -> Repay(1) -> 0/0.
        company = InstallWorld(3, "sup", money: 0.0, loanCount: 0, maxLoanCount: 10);
        r = ApplyLoan(borrow: true, count: 3, companyId: 3);
        bool okBorrow = !r.Rejected && company.LoanCount == 3 && Math.Abs(company.Money - 75000.0) < 0.001;
        r = ApplyLoan(borrow: false, count: 2, companyId: 3);
        bool okRepay2 = !r.Rejected && company.LoanCount == 1 && Math.Abs(company.Money - 25000.0) < 0.001;
        r = ApplyLoan(borrow: false, count: 1, companyId: 3);
        bool okRepay1 = !r.Rejected && company.LoanCount == 0 && Math.Abs(company.Money) < 0.001;
        Check("host: нормальный цикл Borrow(3) -> Repay(2) -> Repay(1) без отказов",
            okBorrow && okRepay2 && okRepay1,
            $"borrow={okBorrow} repay2={okRepay2} repay1={okRepay1} loan={company.LoanCount} money={company.Money}");

        r = ApplyLoan(borrow: false, count: 0, companyId: 3);
        Check("host: Repay(0) -> Reject apply_error, без мутации",
            r.Rejected && r.Reason == "apply_error" && company.LoanCount == 0 && Math.Abs(company.Money) < 0.001,
            $"rejected={r.Rejected}/{r.Reason ?? "<null>"} loan={company.LoanCount} money={company.Money}");
        CleanupWorld();

        // Денежный гейт сохранён: деньги есть только на 1 шаг.
        company = InstallWorld(3, "sup", money: 24999.0, loanCount: 2, maxLoanCount: 10);
        r = ApplyLoan(borrow: false, count: 1, companyId: 3);
        Check("host: Repay(1) при Money=24999 < LoanStep -> Reject, LoanCount=2/Money=24999",
            r.Rejected && r.Reason == "loan_limit_reached" && company.LoanCount == 2 && Math.Abs(company.Money - 24999.0) < 0.001,
            $"rejected={r.Rejected}/{r.Reason ?? "<null>"} loan={company.LoanCount} money={company.Money}");
        r = ApplyLoan(borrow: false, count: 2, companyId: 3);
        Check("host: Repay(2) при деньгах на 1 шаг -> Reject, LoanCount=2",
            r.Rejected && r.Reason == "loan_limit_reached" && company.LoanCount == 2,
            $"rejected={r.Rejected}/{r.Reason ?? "<null>"} loan={company.LoanCount}");
        CleanupWorld();

        // ∞-деньги: ванильный CanRepay(int.MaxValue)=true; инвариант count <= LoanCount обязан отсечь.
        company = InstallWorld(3, "sup", money: double.PositiveInfinity, loanCount: 1, maxLoanCount: 10);
        r = ApplyLoan(borrow: false, count: int.MaxValue, companyId: 3);
        Check("host: Repay(int.MaxValue) при ∞-деньгах и LoanCount=1 -> Reject, LoanCount=1 (не огромный минус)",
            r.Rejected && r.Reason == "loan_limit_reached" && company.LoanCount == 1 && double.IsPositiveInfinity(company.Money),
            $"rejected={r.Rejected}/{r.Reason ?? "<null>"} loan={company.LoanCount} money={company.Money}");
        r = ApplyLoan(borrow: false, count: 1, companyId: 3);
        Check("host: при ∞-деньгах обычный Repay(1) из LoanCount=1 проходит -> 0",
            !r.Rejected && company.LoanCount == 0,
            $"rejected={r.Rejected}/{r.Reason ?? "<null>"} loan={company.LoanCount}");
        CleanupWorld();

        // Унаследованный испорченный сейв с LoanCount=-1: заём лечит счётчик к 0,
        // отрицательное значение больше не создаётся.
        company = InstallWorld(3, "sup", money: 0.0, loanCount: -1, maxLoanCount: 10);
        r = ApplyLoan(borrow: true, count: 1, companyId: 3);
        Check("host: Borrow(1) из унаследованного LoanCount=-1 -> LoanCount=0, Money=25000 (лечение)",
            !r.Rejected && company.LoanCount == 0 && Math.Abs(company.Money - 25000.0) < 0.001,
            $"rejected={r.Rejected}/{r.Reason ?? "<null>"} loan={company.LoanCount} money={company.Money}");
        r = ApplyLoan(borrow: false, count: 1, companyId: 3);
        Check("host: после лечения Repay(1) из 0 -> Reject, LoanCount=0",
            r.Rejected && r.Reason == "loan_limit_reached" && company.LoanCount == 0,
            $"rejected={r.Rejected}/{r.Reason ?? "<null>"} loan={company.LoanCount}");
    }

    // ================= C. Клиентский MoneySync =================

    private static void MoneySyncNegativeLoanCount()
    {
        var company = InstallWorld(1, "sup", money: 1000.0, loanCount: 0, maxLoanCount: 10);
        var handler = typeof(EconomyMessages).GetMethod("HandleCase_MoneySync", BindingFlags.Instance | BindingFlags.NonPublic);
        Check("moneysync: private HandleCase_MoneySync найден", handler != null);
        var instance = (EconomyMessages)RuntimeHelpers.GetUninitializedObject(typeof(EconomyMessages));

        // Позитивный контроль: обычный LoanCount применяется.
        handler.Invoke(instance, new object[]
        {
            new NetMessage { Type = MsgType.MoneySync, CompanyId = 1, Money = 1000.0, LoanCount = 3 }, 0
        });
        Check("moneysync: LoanCount=3 применяется к клиентской компании", company.LoanCount == 3,
            $"LoanCount={company.LoanCount}");

        // Хост прислал -1: раньше ранний return применял деньги, но не LoanCount.
        handler.Invoke(instance, new object[]
        {
            new NetMessage { Type = MsgType.MoneySync, CompanyId = 1, Money = 5000.0, LoanCount = -1 }, 0
        });
        Console.WriteLine($"MONEYSYNC-NEG: после msg(LoanCount=-1, Money=5000): Money={company.Money} LoanCount={company.LoanCount}");
        Check("moneysync: msg(LoanCount=-1, Money=5000) -> Money=5000 И LoanCount=-1 (хост — источник истины)",
            Math.Abs(company.Money - 5000.0) < 0.001 && company.LoanCount == -1,
            $"Money={company.Money} LoanCount={company.LoanCount}");

        // LoanCount меняется, даже когда деньги уже совпадают (дельта 0).
        handler.Invoke(instance, new object[]
        {
            new NetMessage { Type = MsgType.MoneySync, CompanyId = 1, Money = 5000.0, LoanCount = -2 }, 0
        });
        Check("moneysync: LoanCount=-2 при нулевой дельте денег тоже применяется",
            Math.Abs(company.Money - 5000.0) < 0.001 && company.LoanCount == -2,
            $"Money={company.Money} LoanCount={company.LoanCount}");

        // Возврат к неотрицательному состоянию тоже применяется — расхождение лечится.
        handler.Invoke(instance, new object[]
        {
            new NetMessage { Type = MsgType.MoneySync, CompanyId = 1, Money = 5000.0, LoanCount = 0 }, 0
        });
        Check("moneysync: LoanCount=0 после отрицательного применяется (расхождение лечится)",
            company.LoanCount == 0, $"LoanCount={company.LoanCount}");
    }
}
