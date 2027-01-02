using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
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

// Аудит экономики v206 (E-09, E-10). Детерминированный набор: headless-мир без Unity
// (приём из audit-econ-2026-12-21/copy/patchtest/Features/EconAuditTests.cs) + source-order
// проверки для веток, которые нельзя поднять без настоящего RegionManager/сеттера.
internal static partial class EconRegionLabTests
{

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static bool _netSaved;
    private static NetSession _prevNet;
    private static object _prevIsHost;
    private static object _prevIsActive;
    private static object _prevPeers;

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("== ECON REGION/LAB: E-09 + E-10 ==");
        Guard("Region_EmptyAreaZeroPrice", Region_EmptyAreaZeroPrice);
        Guard("Region_HiddenRejectedBeforeChargeOrUnlock", Region_HiddenRejectedBeforeChargeOrUnlock);
#if !GAME_089
        // в 0.89 открыть можно любой видимый регион, соседство не проверяется
        Guard("Region_NonAdjacentRejectedBeforeCharge", Region_NonAdjacentRejectedBeforeCharge);
#endif
        Guard("Region_VisiblePathStillCharges", Region_VisiblePathStillCharges);
        Guard("Region_SecondLicensePathUnaffected", Region_SecondLicensePathUnaffected);
        Guard("Region_LateFaultNoRefund", Region_LateFaultNoRefund);
        Guard("SecondLicense_ChargeFaultRefunds", SecondLicense_ChargeFaultRefunds);
        Guard("Build_ChargeFaultIsNotSwallowed", Build_ChargeFaultIsNotSwallowed);
        Guard("CityFund_ChargeFaultRefunds", CityFund_ChargeFaultRefunds);
        Guard("Region_SourceGuardOrder", Region_SourceGuardOrder);
        Guard("Lab_ResearchIdZero_HostRejectedBeforeMutation", Lab_ResearchIdZero_HostRejectedBeforeMutation);
        Guard("Lab_ResearchIdZero_ClientNoOp", Lab_ResearchIdZero_ClientNoOp);
        Guard("Lab_ResearchIdZero_ReplayNoOp", Lab_ResearchIdZero_ReplayNoOp);
        Guard("Lab_SourceGuardAndUncoveredOrder", Lab_SourceGuardAndUncoveredOrder);
        Console.WriteLine(_failed == 0 ? "ECON-REGION-LAB: ALL OK" : $"ECON-REGION-LAB: {_failed} FAILED");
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
            Console.WriteLine("SUITE-EXCEPTION " + name + ": " + ex);
            Check(name + " (сьют не бросил неожиданное исключение)", false);
        }
        finally
        {
            try
            {
                Cleanup();
            }
            catch (Exception ex)
            {
                Console.WriteLine("cleanup: " + ex.Message);
            }
        }
    }

    private static string Describe(Exception ex)
    {
        if (ex == null) return "<no exception>";
        return ex.GetType().Name + ": " + ex.Message;
    }

    internal static FieldInfo Field(Type type, string name)
    {
        var field = type.GetField(name, Any);
        if (field == null)
        {
            throw new InvalidOperationException($"Field {type.FullName}.{name} not found");
        }
        return field;
    }

    // ================= подставной мир без Unity =================

    private static readonly List<(FieldInfo Field, object Previous)> _injected = new();

    // Static-поля подменяем DynamicMethod'ом (stsfld), а не FieldInfo.SetValue: SetValue
    // дёргает статический конструктор объявляющего/типового аргумента, а у CompanyManager
    // cctor делает Shader.PropertyToID(...) -> ECall SecurityException в plain dotnet.
    private static void SetStaticField(FieldInfo field, object value)
    {
        var dm = new DynamicMethod("EconRegionLabSetStatic", typeof(void), new[] { typeof(object) },
            typeof(EconRegionLabTests).Module, skipVisibility: true);
        var il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, field.DeclaringType);
        il.Emit(OpCodes.Stsfld, field);
        il.Emit(OpCodes.Ret);
        ((Action<object>)dm.CreateDelegate(typeof(Action<object>)))(value);
    }

    internal static void SetInstanceField(FieldInfo field, object target, object value)
    {
        var dm = new DynamicMethod("EconRegionLabSetInstance", typeof(void), new[] { typeof(object), typeof(object) },
            typeof(EconRegionLabTests).Module, skipVisibility: true);
        var il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, field.DeclaringType);
        il.Emit(OpCodes.Ldarg_1);
        if (field.FieldType.IsValueType) il.Emit(OpCodes.Unbox_Any, field.FieldType);
        else il.Emit(OpCodes.Castclass, field.FieldType);
        il.Emit(OpCodes.Stfld, field);
        il.Emit(OpCodes.Ret);
        ((Action<object, object>)dm.CreateDelegate(typeof(Action<object, object>)))(target, value);
    }

    internal static void Inject(FieldInfo field, object value)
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

    internal static void SetFakeNet(bool isHost, bool isActive)
    {
        if (!_netSaved)
        {
            _prevNet = ModEntry.Net;
            _prevIsHost = SharedState.Raw("VTMP.IsHost");
            _prevIsActive = SharedState.Raw("VTMP.IsActive");
            // пустая аудитория: Broadcast/HasAudience не должны трогать неинициализированный NetSession
            _prevPeers = SharedState.Raw("VTMP.PeersByKey");
            _netSaved = true;
        }
        SharedState.Set("VTMP.IsHost", isHost);
        SharedState.Set("VTMP.IsActive", isActive);
        SharedState.Set("VTMP.PeersByKey", new ConcurrentDictionary<int, object>());
        ModEntry.Net = (NetSession)RuntimeHelpers.GetUninitializedObject(typeof(NetSession));
    }

    private static void RestoreFakeNet()
    {
        if (!_netSaved) return;
        ModEntry.Net = _prevNet;
        SharedState.Set("VTMP.IsHost", _prevIsHost);
        SharedState.Set("VTMP.IsActive", _prevIsActive);
        SharedState.Set("VTMP.PeersByKey", _prevPeers);
        _netSaved = false;
    }

    internal static void InstallMoneyWorld(double inflation, params (byte Id, string Guid, double Money)[] companies)
    {
        var records = new List<CompanyRecord>();
        var byId = new Dictionary<byte, Company>();
        bool first = true;
        foreach (var c in companies)
        {
            records.Add(new CompanyRecord { Guid = c.Guid, CompanyId = c.Id, Name = c.Guid, IsMain = first });
            first = false;
            var company = new Company();
            company.Id = c.Id;
            if (c.Money != 0.0)
            {
                company.AddMoney(c.Money, BudgetItem.Other, false);
            }
            byId[c.Id] = company;
        }
        CompanyRegistry.LoadFrom(records, new List<PlayerBinding>(), "separate");
        var manager = (CompanyManager)RuntimeHelpers.GetUninitializedObject(typeof(CompanyManager));
        SetInstanceField(Field(typeof(CompanyManager), "_idToCompany"), manager, byId);
        Inject(Field(typeof(Manager<CompanyManager>), "<Current>k__BackingField"), manager);
        var inflationManager = (InflationManager)RuntimeHelpers.GetUninitializedObject(typeof(InflationManager));
        Field(typeof(InflationManager), "<ExpensesInflation>k__BackingField").SetValue(inflationManager, inflation);
        Inject(Field(typeof(LazyManager<InflationManager>), "_current"), inflationManager);
    }

    internal static void InstallRegionManager(params Region[] regions)
    {
        var manager = (RegionManager)RuntimeHelpers.GetUninitializedObject(typeof(RegionManager));
        SetInstanceField(Field(typeof(RegionManager), "_regions"), manager, new List<Region>(regions));
        Inject(Field(typeof(Manager<RegionManager>), "<Current>k__BackingField"), manager);
    }

    internal static Region MakeRegion(int id, RegionState state, int areaCount, int tier)
    {
        var region = (Region)RuntimeHelpers.GetUninitializedObject(typeof(Region));
        SetInstanceField(Field(typeof(Region), "<Id>k__BackingField"), region, id);
        SetInstanceField(Field(typeof(Region), "<State>k__BackingField"), region, state);
        SetInstanceField(Field(typeof(Region), "<Tier>k__BackingField"), region, tier);
        SetInstanceField(Field(typeof(Region), "_cities"), region, new List<City>());
        SetInstanceField(Field(typeof(Region), "_deposits"), region, new List<Deposit>());
        var area = new HashSet<Xz>();
        for (int i = 0; i < areaCount; i++)
        {
            area.Add(new Xz(i, 0));
        }
        SetInstanceField(Field(typeof(Region), "<Area>k__BackingField"), region, area);
        return region;
    }

    private static RegionState RegionStateOf(Region region)
    {
        return (RegionState)Field(typeof(Region), "<State>k__BackingField").GetValue(region);
    }

    internal static void Cleanup()
    {
        RestoreInjected();
        RestoreFakeNet();
        CompanyRegistry.LoadFrom(new List<CompanyRecord>(), new List<PlayerBinding>(), "coop");
        CompanyRegions.Clear();
        MutationJournal.Reset();
        MpTaint.Reset();
        MpOpContext.EndOp();
    }

    // ================= E-09: только Visible регион =================

    // R-2: Region.Price = InflateExpenses(LevelToValue(Area.Count*16, 1.55, Tier));
    // Area.Count=0 -> 0 при любом Tier. Факт остаётся, но Hidden до цены/UnlockRegion
    // больше не доходит (проверка State == Visible в ApplyRegionUnlock).
    private static void Region_EmptyAreaZeroPrice()
    {
        Cleanup();
        InstallMoneyWorld(1.0);
        try
        {
            double t0 = Helper.LevelToValue(0.0, 1.5499999523162842, 0);
            double t3 = Helper.LevelToValue(0.0, 1.5499999523162842, 3);
            Check("E-09: Helper.LevelToValue(0, 1.55, tier) == 0 (tier 0 и 3)", t0 == 0.0 && t3 == 0.0, $"{t0},{t3}");

            var region = MakeRegion(900, RegionState.Hidden, areaCount: 0, tier: 3);
            double price = region.Price;
            Console.WriteLine($"E-09: Region.Price при Area.Count=0, Tier=3, ExpensesInflation=1.0 -> {price}");
            Check("E-09: Region.Price при пустом Area == 0 (цена лицензии региону не считается)",
                price == 0.0, price.ToString());
        }
        finally
        {
            Cleanup();
        }
    }

    // HIDDEN-регион: старый код проходил проверки (region != null, State != Unlocked),
    // списывал Price=0 и звал UnlockRegion. Теперь Reject("no_region") до ChargeRegionPrice/
    // UnlockRegion: State остаётся Hidden, деньги не двигаются, PartialApply нет.
    private static void Region_HiddenRejectedBeforeChargeOrUnlock()
    {
        Cleanup();
        const double money = 5000.0;
        InstallMoneyWorld(1.0, (1, "g", money));
        var company = CompanyResolver.Resolve(1);
        var hidden = MakeRegion(900, RegionState.Hidden, areaCount: 0, tier: 3);
        InstallRegionManager(hidden);
        SetFakeNet(isHost: true, isActive: true);
        try
        {
            MpOpContext.BeginApply();
            MutationJournal.Reset();
            MutationJournal.Open();
            var msg = new NetMessage { Type = MsgType.RegionUnlockIntent, RegionId = 900, CompanyId = 1 };
            Exception escaped = null;
            try
            {
                EconomyIntents.Handle(msg);
            }
            catch (Exception ex)
            {
                escaped = ex;
            }
            Check("E-09: HIDDEN RegionUnlockIntent не бросает наружу", escaped == null, Describe(escaped));
            Check("E-09: HIDDEN отклонён (RejectedThisOp, reason=no_region)",
                MpOpContext.RejectedThisOp && MpOpContext.RejectReason == "no_region",
                $"rejected={MpOpContext.RejectedThisOp} reason={MpOpContext.RejectReason ?? "<null>"}");
            Check("E-09: HIDDEN не дошёл до UnlockRegion (PartialApply=false)",
                !MpOpContext.PartialApply, MpOpContext.PartialReason ?? "<none>");
            Check("E-09: HIDDEN деньги компании не изменились",
                company != null && company.Money == money, company?.Money.ToString() ?? "<null>");
            Check("E-09: HIDDEN State остался Hidden", RegionStateOf(hidden) == RegionState.Hidden, RegionStateOf(hidden).ToString());
            Check("E-09: HIDDEN ResolveResult(true) == Rejected (не Failed)",
                MpOpContext.ResolveResult(true) == ApplyResult.Rejected, MpOpContext.ResolveResult(true).ToString());
            Check("E-09: HIDDEN журнал мутаций пуст/не incomplete (откат не требовался)", MutationJournal.Usable);
        }
        finally
        {
            MpOpContext.EndOp();
            MutationJournal.Close();
            RestoreFakeNet();
        }
    }

    // VISIBLE-регион должен пройти проверку State и дойти до ChargeRegionPrice: при нехватке
    // денег отказ именно no_money_region (а не no_region), State/деньги не меняются.
    private static void Region_VisiblePathStillCharges()
    {
        Cleanup();
        const double money = 100.0;
        InstallMoneyWorld(1.0, (1, "g", money));
        var company = CompanyResolver.Resolve(1);
        var visible = MakeRegion(901, RegionState.Visible, areaCount: 1000, tier: 0);
        // Новое правило 25.12: Visible открывается только рядом с уже открытым регионом.
        // Якорь с теми же (нулевыми) границами делает visible соседним.
        InstallRegionManager(MakeRegion(909, RegionState.Unlocked, areaCount: 1, tier: 0), visible);
        SetFakeNet(isHost: true, isActive: true);
        try
        {
            MpOpContext.BeginApply();
            MutationJournal.Reset();
            MutationJournal.Open();
            double price = visible.Price;
            var msg = new NetMessage { Type = MsgType.RegionUnlockIntent, RegionId = 901, CompanyId = 1 };
            Exception escaped = null;
            try
            {
                EconomyIntents.Handle(msg);
            }
            catch (Exception ex)
            {
                escaped = ex;
            }
            Check("E-09: VISIBLE RegionUnlockIntent не бросает наружу", escaped == null, Describe(escaped));
            Check("E-09: VISIBLE проходит State-гард и упирается в цену (reason=no_money_region, price>0)",
                MpOpContext.RejectedThisOp && MpOpContext.RejectReason == "no_money_region" && price > 0.0,
                $"rejected={MpOpContext.RejectedThisOp} reason={MpOpContext.RejectReason ?? "<null>"} price={price}");
            Check("E-09: VISIBLE не дошёл до UnlockRegion (PartialApply=false)", !MpOpContext.PartialApply,
                MpOpContext.PartialReason ?? "<none>");
            Check("E-09: VISIBLE State остался Visible и деньги не списаны",
                RegionStateOf(visible) == RegionState.Visible && company != null && company.Money == money,
                $"{RegionStateOf(visible)} money={company?.Money}");
        }
        finally
        {
            MpOpContext.EndOp();
            MutationJournal.Close();
            RestoreFakeNet();
        }
    }

    // Соседний гейт обновления 25.12: Visible без открытого соседа — это кнопка «Got it»,
    // а не покупка. Хост обязан отклонить ДО цены и списания, не через исключение UnlockRegion.
    private static void Region_NonAdjacentRejectedBeforeCharge()
    {
        Cleanup();
        const double money = 5000.0;
        InstallMoneyWorld(1.0, (1, "g", money));
        var company = CompanyResolver.Resolve(1);
        var visible = MakeRegion(903, RegionState.Visible, areaCount: 1000, tier: 0);
        InstallRegionManager(visible);
        SetFakeNet(isHost: true, isActive: true);
        try
        {
            MpOpContext.BeginApply();
            MutationJournal.Reset();
            MutationJournal.Open();
            Exception escaped = null;
            try
            {
                EconomyIntents.Handle(new NetMessage { Type = MsgType.RegionUnlockIntent, RegionId = 903, CompanyId = 1 });
            }
            catch (Exception ex)
            {
                escaped = ex;
            }
            Check("E-09: несоседний Visible отклонён без исключения", escaped == null, Describe(escaped));
            Check("E-09: несоседний Visible -> Reject(no_region) до денег",
                MpOpContext.RejectedThisOp && MpOpContext.RejectReason == "no_region" && !MpOpContext.PartialApply,
                $"rejected={MpOpContext.RejectedThisOp} reason={MpOpContext.RejectReason ?? "<null>"} partial={MpOpContext.PartialReason ?? "<none>"}");
            Check("E-09: несоседний Visible не списал деньги и не изменил State",
                company != null && company.Money == money && RegionStateOf(visible) == RegionState.Visible,
                $"money={company?.Money} state={RegionStateOf(visible)}");
            Check("E-09: несоседний Visible ResolveResult(true) == Rejected",
                MpOpContext.ResolveResult(true) == ApplyResult.Rejected, MpOpContext.ResolveResult(true).ToString());
        }
        finally
        {
            MpOpContext.EndOp();
            MutationJournal.Close();
            RestoreFakeNet();
        }
    }

    // Вторая лицензия на уже открытый (Unlocked) регион идёт веткой ApplyExtraLicense ДО
    // проверки Visible: списание цены и выдача лицензии сохранены.
    private static void Region_SecondLicensePathUnaffected()
    {
        Cleanup();
        const double money = 5000.0;
        InstallMoneyWorld(1.0, (1, "g", money));
        var company = CompanyResolver.Resolve(1);
        var unlocked = MakeRegion(902, RegionState.Unlocked, areaCount: 100, tier: 0);
        InstallRegionManager(unlocked);
        SetFakeNet(isHost: true, isActive: true);
        try
        {
            MpOpContext.BeginApply();
            MutationJournal.Reset();
            MutationJournal.Open();
            double price = unlocked.Price;
            bool hadLicenseBefore = CompanyRegions.HasLicense("g", 902);
            var msg = new NetMessage { Type = MsgType.RegionUnlockIntent, RegionId = 902, CompanyId = 1 };
            Exception escaped = null;
            try
            {
                EconomyIntents.Handle(msg);
            }
            catch (Exception ex)
            {
                escaped = ex;
            }
            bool hasLicenseAfter = CompanyRegions.HasLicense("g", 902);
            Check("E-09: вторая лицензия (Unlocked) не бросает наружу", escaped == null, Describe(escaped));
            Check("E-09: вторая лицензия не отклонена State-гардом",
                !MpOpContext.RejectedThisOp && !MpOpContext.PartialApply,
                $"rejected={MpOpContext.RejectedThisOp} reason={MpOpContext.RejectReason ?? "<null>"} partial={MpOpContext.PartialReason ?? "<none>"}");
            Check("E-09: вторая лицензия списала Price и выдала лицензию",
                price > 0.0 && company != null && Math.Abs(company.Money - (money - price)) < 1e-6
                && !hadLicenseBefore && hasLicenseAfter,
                $"price={price} money={company?.Money} before={hadLicenseBefore} after={hasLicenseAfter}");
            Check("E-09: вторая лицензия не изменила State (остался Unlocked)",
                RegionStateOf(unlocked) == RegionState.Unlocked, RegionStateOf(unlocked).ToString());
        }
        finally
        {
            MpOpContext.EndOp();
            MutationJournal.Close();
            RestoreFakeNet();
        }
    }

    // ================= сбой посреди оплаты =================

    internal static void SetEvent(object target, string name, Delegate handler)
    {
        SetInstanceField(Field(target.GetType(), name), target, handler);
    }

    // Регион уже открылся, а дальше игра упала. Закрыть регион обратно нельзя, поэтому и возврат денег
    // недопустим: иначе регион доставался даром. Откат обязан отказать, дальше хост берёт последний сейв.
    private static void Region_LateFaultNoRefund()
    {
        Cleanup();
        const double money = 5000.0;
        InstallMoneyWorld(1.0, (1, "g", money));
        var company = CompanyResolver.Resolve(1);
        var anchor = MakeRegion(909, RegionState.Unlocked, areaCount: 1, tier: 0);
        var visible = MakeRegion(904, RegionState.Visible, areaCount: 100, tier: 0);
        InstallRegionManager(anchor, visible);
        var manager = Manager<RegionManager>.Current;
        var index = new Dictionary<Xz, Region>();
        for (int x = -3; x <= 3; x++)
        {
            for (int z = -3; z <= 3; z++)
            {
                index[new Xz(x, z)] = anchor;
            }
        }
        SetInstanceField(Field(typeof(RegionManager), "_indexToRegion"), manager, index);
        SetEvent(manager, "RegionStateChanged", (Action<Region>)(_ => throw new InvalidOperationException("fault injection: region")));
        SetFakeNet(isHost: true, isActive: true);
        try
        {
            MpOpContext.BeginApply();
            MutationJournal.Reset();
            MutationJournal.Open();
            double price = visible.Price;
            EconomyIntents.Handle(new NetMessage { Type = MsgType.RegionUnlockIntent, RegionId = 904, CompanyId = 1 });
            Check("late region fault: the region did open and the price was taken",
                price > 0.0 && RegionStateOf(visible) == RegionState.Unlocked && Math.Abs(company.Money - (money - price)) < 1e-6,
                $"state={RegionStateOf(visible)} price={price} money={company.Money} reason={MpOpContext.PartialReason}");
            Check("late region fault: the command fails",
                MpOpContext.ResolveResult(true) == ApplyResult.Failed, MpOpContext.PartialReason ?? "<none>");
            bool rolledBack = MutationJournal.Rollback();
            Check("late region fault: no refund while the region stays open",
                !rolledBack && Math.Abs(company.Money - (money - price)) < 1e-6, $"rolledBack={rolledBack} money={company.Money}");
        }
        finally
        {
            MpOpContext.EndOp();
            MutationJournal.Close();
            RestoreFakeNet();
        }
    }

    // Деньги за вторую лицензию уже ушли, а списание упало: откат возвращает их, лицензии нет.
    private static void SecondLicense_ChargeFaultRefunds()
    {
        Cleanup();
        const double money = 5000.0;
        InstallMoneyWorld(1.0, (1, "g", money));
        var company = CompanyResolver.Resolve(1);
        InstallRegionManager(MakeRegion(905, RegionState.Unlocked, areaCount: 100, tier: 0));
        SetFakeNet(isHost: true, isActive: true);
        try
        {
            MpOpContext.BeginApply();
            MutationJournal.Reset();
            MutationJournal.Open();
            SetEvent(company, "BudgetChanged", (Action<double, BudgetItem>)((_, _) => throw new InvalidOperationException("fault injection: budget")));
            EconomyIntents.Handle(new NetMessage { Type = MsgType.RegionUnlockIntent, RegionId = 905, CompanyId = 1 });
            SetEvent(company, "BudgetChanged", null);
            Check("second licence: the charge fault fails the command", MpOpContext.ResolveResult(true) == ApplyResult.Failed);
            bool rolledBack = MutationJournal.Rollback();
            Check("second licence: the money comes back and no licence is given",
                rolledBack && Math.Abs(company.Money - money) < 1e-6 && !CompanyRegions.HasLicense("g", 905),
                $"rolledBack={rolledBack} money={company.Money} licence={CompanyRegions.HasLicense("g", 905)}");
        }
        finally
        {
            MpOpContext.EndOp();
            MutationJournal.Close();
            RestoreFakeNet();
        }
    }

    // Списание за постройку и пути упало: сбой обязан дойти до отката, а не остаться строкой в логе.
    private static void Build_ChargeFaultIsNotSwallowed()
    {
        Cleanup();
        InstallMoneyWorld(1.0, (1, "g", 5000.0));
        var company = CompanyResolver.Resolve(1);
        SetFakeNet(isHost: true, isActive: true);
        var building = (Lab)RuntimeHelpers.GetUninitializedObject(typeof(Lab));
        SetCachedPtr(building, new IntPtr(1));
        SetEvent(company, "BudgetChanged", (Action<double, BudgetItem>)((_, _) => throw new InvalidOperationException("fault injection: budget")));
        try
        {
            Check("building: a failed charge reaches the rollback", ChargeThrows(typeof(RemoteBuild), "ChargeHostForRemoteBuild", company, building, 100.0));
            Check("track: a failed charge reaches the rollback", ChargeThrows(typeof(TrackSync), "ChargeHost", company, 100.0));
        }
        finally
        {
            SetCachedPtr(building, IntPtr.Zero);
            RestoreFakeNet();
        }
    }

    // Списание за рост города прошло и тут же упало: город не тронут, деньги обязаны вернуться.
    private static void CityFund_ChargeFaultRefunds()
    {
        Cleanup();
        InstallMoneyWorld(1.0, (1, "g", 5000.0));
        var company = CompanyResolver.Resolve(1);
        SetFakeNet(isHost: true, isActive: true);
        try
        {
            MutationJournal.Reset();
            MutationJournal.Open();
            SetEvent(company, "BudgetChanged", (Action<double, BudgetItem>)((_, _) => throw new InvalidOperationException("fault injection: budget")));
            bool threw = ChargeThrows(typeof(CityFundIntentSteps), "ChargeAndFund", null, null, company, 100.0);
            SetEvent(company, "BudgetChanged", null);
            bool rolledBack = MutationJournal.Rollback();
            Check("city fund: the money of a failed charge comes back", threw && rolledBack && Math.Abs(company.Money - 5000.0) < 1e-6,
                $"threw={threw} rolledBack={rolledBack} money={company.Money}");
        }
        finally
        {
            MutationJournal.Close();
            RestoreFakeNet();
        }
    }

    private static bool ChargeThrows(Type type, string method, params object[] args)
    {
        try
        {
            type.GetMethod(method, Any).Invoke(null, args);
            return false;
        }
        catch (TargetInvocationException ex)
        {
            Console.WriteLine($"  {method}: {ex.InnerException?.Message}");
            return ex.InnerException is InvalidOperationException;
        }
    }

    // ================= E-10: LabResearchIntent{ResearchId=0} =================

    // Прямая запись m_CachedPtr (не static-поле) через DynamicMethod: FieldInfo.SetValue
    // дёргает статический конструктор UnityEngine.Object и падает в plain dotnet.
    internal static void SetCachedPtr(object target, IntPtr pointer)
    {
        var field = typeof(UnityEngine.Object).GetField("m_CachedPtr", BindingFlags.Instance | BindingFlags.NonPublic);
        var dm = new DynamicMethod("EconRegionLabSetCachedPtr", typeof(void),
            new[] { typeof(UnityEngine.Object), typeof(IntPtr) },
            typeof(EconRegionLabTests).Module, skipVisibility: true);
        var il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, field);
        il.Emit(OpCodes.Ret);
        var setter = (Action<UnityEngine.Object, IntPtr>)dm.CreateDelegate(typeof(Action<UnityEngine.Object, IntPtr>));
        setter((UnityEngine.Object)target, pointer);
    }

    // «Живая» Lab без Unity + BuildingManager с единственным зданием, чтобы
    // BuildCapture.FindByRef находил её по BuildingRefDto (приём из EconAuditTests).
    internal static Lab MakeLab(out BuildingRefDto labRef)
    {
        var lab = (Lab)RuntimeHelpers.GetUninitializedObject(typeof(Lab));
        SetInstanceField(Field(typeof(Lab), "_itemToRequiredCount"), lab, new Dictionary<Item, int>());
        SetInstanceField(Field(typeof(Lab), "_research"), lab, new Research());
        SetCachedPtr(lab, (IntPtr)1);

        var shared = (LabSharedData)RuntimeHelpers.GetUninitializedObject(typeof(LabSharedData));
        SetInstanceField(Field(typeof(BuildingSharedData), "<AssetId>k__BackingField"), shared, 4242);
        SetInstanceField(Field(typeof(Building), "_sharedData"), lab, shared);
        SetInstanceField(Field(typeof(Building), "<Position>k__BackingField"), lab, new Xyz(11, 5, 33));
        SetInstanceField(Field(typeof(Building), "_rotation"), lab, (BuildingRotation)2);

        var manager = (BuildingManager)RuntimeHelpers.GetUninitializedObject(typeof(BuildingManager));
        var buildings = new UniqueList<Building>();
        buildings.Add(lab);
        Field(typeof(BuildingManager), "_buildings").SetValue(manager, buildings);
        Inject(Field(typeof(LazyManager<BuildingManager>), "_current"), manager);

        labRef = new BuildingRefDto { AssetId = 4242, X = 11, Y = 5, Z = 33, Rotation = 2, Shape = 0 };
        return lab;
    }

    private static void Lab_ResearchIdZero_HostRejectedBeforeMutation()
    {
        Cleanup();
        var lab = MakeLab(out var labRef);
        var sentinel = new Item();
        var required = (Dictionary<Item, int>)Field(typeof(Lab), "_itemToRequiredCount").GetValue(lab);
        required[sentinel] = 7;
        object dummyResearch = Field(typeof(Lab), "_research").GetValue(lab);
        SetFakeNet(isHost: true, isActive: true);
        try
        {
            MpOpContext.BeginApply();
            MutationJournal.Reset();
            MutationJournal.Open();
            var msg = new NetMessage { Type = MsgType.LabResearchIntent, LabRef = labRef, ResearchId = 0 };
            Exception escaped = null;
            try
            {
                EconomyIntents.Handle(msg);
            }
            catch (Exception ex)
            {
                escaped = ex;
            }
            Check("E-10: host Handle(LabResearchIntent, ResearchId=0) не бросает наружу",
                escaped == null, Describe(escaped));
            Check("E-10: host отклоняет ResearchId=0 до мутации (Rejected, research_not_unlocked)",
                MpOpContext.RejectedThisOp && MpOpContext.RejectReason == "research_not_unlocked",
                $"rejected={MpOpContext.RejectedThisOp} reason={MpOpContext.RejectReason ?? "<null>"}");
            Check("E-10: host не пометил частичное применение (NRE в RequestItems не случился)",
                !MpOpContext.PartialApply, MpOpContext.PartialReason ?? "<none>");
            Check("E-10: lab._research не изменён (остался прежний)",
                ReferenceEquals(Field(typeof(Lab), "_research").GetValue(lab), dummyResearch),
                Field(typeof(Lab), "_research").GetValue(lab)?.GetType().Name ?? "<null>");
            Check("E-10: lab._itemToRequiredCount не очищен (сеттер Lab.set_Research не входил)",
                required.Count == 1 && required.ContainsKey(sentinel) && required[sentinel] == 7,
                $"count={required.Count}");
            Check("E-10: host ResolveResult(true) == Rejected (не Failed; ложного отката нет)",
                MpOpContext.ResolveResult(true) == ApplyResult.Rejected, MpOpContext.ResolveResult(true).ToString());
            Check("E-10: MpTaint не взведён", !MpTaint.Active);
        }
        finally
        {
            MpOpContext.EndOp();
            MutationJournal.Close();
            RestoreFakeNet();
        }
    }

    // Клиентский broadcast с ResearchId=0 (SendAllLabResearch шлёт его для пустой лабы):
    // безопасный no-op без NRE, без мутации и без залипшего RejectedThisOp на клиенте.
    private static void Lab_ResearchIdZero_ClientNoOp()
    {
        Cleanup();
        var lab = MakeLab(out var labRef);
        var sentinel = new Item();
        var required = (Dictionary<Item, int>)Field(typeof(Lab), "_itemToRequiredCount").GetValue(lab);
        required[sentinel] = 7;
        object dummyResearch = Field(typeof(Lab), "_research").GetValue(lab);
        SetFakeNet(isHost: false, isActive: true);
        try
        {
            MpOpContext.BeginApply();
            MutationJournal.Reset();
            MutationJournal.Open();
            var msg = new NetMessage { Type = MsgType.LabResearchIntent, LabRef = labRef, ResearchId = 0 };
            Exception escaped = null;
            try
            {
                EconomyIntents.Handle(msg);
            }
            catch (Exception ex)
            {
                escaped = ex;
            }
            Check("E-10: client broadcast с ResearchId=0 не бросает наружу", escaped == null, Describe(escaped));
            Check("E-10: client ResearchId=0 — no-op без Reject/Partial (флаги не залипают)",
                !MpOpContext.RejectedThisOp && !MpOpContext.PartialApply,
                $"rejected={MpOpContext.RejectedThisOp} partial={MpOpContext.PartialReason ?? "<none>"}");
            Check("E-10: client lab._research и _itemToRequiredCount не изменены",
                ReferenceEquals(Field(typeof(Lab), "_research").GetValue(lab), dummyResearch)
                && required.Count == 1 && required.ContainsKey(sentinel) && required[sentinel] == 7,
                $"researchSame={ReferenceEquals(Field(typeof(Lab), "_research").GetValue(lab), dummyResearch)} count={required.Count}");
            Check("E-10: client ResolveResult(true) == Applied", MpOpContext.ResolveResult(true) == ApplyResult.Applied,
                MpOpContext.ResolveResult(true).ToString());
        }
        finally
        {
            MpOpContext.EndOp();
            MutationJournal.Close();
            RestoreFakeNet();
        }
    }

    // Краш-реплей доверяет журналу: запись с ResearchId=0 не должна ни падать в null-сеттер,
    // ни помечаться потерей (в старом коде Applied-запись 0 могла быть только no-op пустой лабы).
    private static void Lab_ResearchIdZero_ReplayNoOp()
    {
        Cleanup();
        var lab = MakeLab(out var labRef);
        object dummyResearch = Field(typeof(Lab), "_research").GetValue(lab);
        bool prevReplaying = ModEntry.ReplayingJournal;
        ModEntry.ReplayingJournal = true;
        ModEntry.Net = null;
        try
        {
            MpOpContext.BeginApply();
            MutationJournal.Reset();
            MutationJournal.Open();
            var msg = new NetMessage { Type = MsgType.LabResearchIntent, LabRef = labRef, ResearchId = 0 };
            Exception escaped = null;
            try
            {
                EconomyIntents.Handle(msg);
            }
            catch (Exception ex)
            {
                escaped = ex;
            }
            Check("E-10: replay ResearchId=0 не бросает наружу", escaped == null, Describe(escaped));
            Check("E-10: replay ResearchId=0 — no-op без потерь/отказа/мутации",
                !MpOpContext.RejectedThisOp && !MpOpContext.PartialApply
                && ReferenceEquals(Field(typeof(Lab), "_research").GetValue(lab), dummyResearch),
                $"rejected={MpOpContext.RejectedThisOp} partial={MpOpContext.PartialReason ?? "<none>"}");
        }
        finally
        {
            ModEntry.ReplayingJournal = prevReplaying;
            MpOpContext.EndOp();
            MutationJournal.Close();
        }
    }
}
