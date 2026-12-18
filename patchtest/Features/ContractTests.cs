using System;
using System.Collections.Generic;
using System.IO;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Удовлетворённость контрактов (ContractRegistry без игры: время и склад подменяются).
internal static class ContractTests
{
    private static int _failed;

    private const string Supplier = "sup";

    private const string Customer = "cus";

    private const int Item = 7;

    public static int Run()
    {
        _failed = 0;
        CompanyRegistry.Mode = "separate";
        Delivery();
        VisitAggregation();
        FirstDeliveryAfterSign();
        Blocking();
        Rules();
        Schedule();
        Stock();
        VisitCache();
        VanishedCompanies();
        CompanyRegistry.LoadFrom(new List<CompanyRecord>(), new List<PlayerBinding>(), "coop");
        ContractRegistry.ResetForTest();
        Console.WriteLine(_failed == 0 ? "CONTRACTS: ALL OK" : $"CONTRACTS: {_failed} FAILED");
        return _failed == 0 ? 0 : 1;
    }

    private static ContractRecord Seed(double now, float satisfaction = 50f, double lastDelivery = 0.0, params double[] visits)
    {
        ContractRegistry.ResetForTest();
        double clock = now;
        ContractRegistry.NowProvider = () => clock;
        var record = new ContractRecord
        {
            Id = 1,
            ItemId = Item,
            SupplierGuid = Supplier,
            CustomerGuid = Customer,
            SignedAt = 0.0,
            ExpiresAt = 1000.0,
            Satisfaction = satisfaction,
            LastDeliveryAt = lastDelivery,
            LastEvalAt = now,
            Active = true,
            Delivered = lastDelivery > 0.0 ? 5 : 0,
        };
        record.VisitDays.AddRange(visits);
        ContractRegistry.SeedForTest(record);
        return record;
    }

    private static bool Near(float value, float expected)
    {
        return Math.Abs(value - expected) < 0.001f;
    }

    private static void Rules()
    {
        // Контракты: заполненность, обычный ритм, порог сбоя графика
        Check("contract fill: full/half/empty factors",
            ContractMath.FillFactor(1f) == 1f && ContractMath.FillFactor(0.75f) == 1f
            && ContractMath.FillFactor(0.5f) == 0.5f && ContractMath.FillFactor(0.1f) == 0.25f);
        Check("contract typical interval: median of visits",
            System.Math.Abs(ContractMath.TypicalInterval(new System.Collections.Generic.List<double> { 0, 2, 4, 6, 8 }) - 2.0) < 1e-9);
        Check("contract typical interval: too few visits is unknown",
            ContractMath.TypicalInterval(new System.Collections.Generic.List<double> { 0, 2, 4 }) == 0.0);
        Check("contract schedule threshold: twice the interval, at least a day",
            ContractMath.ScheduleFailureThreshold(2.0) == 4.0 && ContractMath.ScheduleFailureThreshold(0.2) == 1.0);
    }

    private static void Delivery()
    {
        var full = Seed(10.0);
        ContractRegistry.OnDelivery(Supplier, Customer, Item, 2.0, 1f);
        Check("delivery: full vehicle +0.6", Near(full.Satisfaction, 50.6f) && full.LastReason == "delivery_ok");

        var half = Seed(10.0);
        ContractRegistry.OnDelivery(Supplier, Customer, Item, 2.0, 0.5f);
        Check("delivery: half-empty vehicle gives half the gain", Near(half.Satisfaction, 50.3f));

        var empty = Seed(10.0);
        ContractRegistry.OnDelivery(Supplier, Customer, Item, 2.0, 0.1f);
        Check("delivery: almost empty gives a quarter and sets the reason",
            Near(empty.Satisfaction, 50.15f) && empty.LastReason == "empty_trucks");

        var slow = Seed(10.0);
        ContractRegistry.OnDelivery(Supplier, Customer, Item, 25.0, 1f);
        Check("delivery: >20 days in transit is -0.3 with reason", Near(slow.Satisfaction, 49.7f) && slow.LastReason == "slow");

        var capped = Seed(10.0);
        for (int i = 0; i < 100; i++)
        {
            ContractRegistry.OnDelivery(Supplier, Customer, Item, 1.0, 1f);
        }
        Check("delivery: daily gain is capped at 12", Near(capped.Satisfaction, 62f));
    }

    private static void Deliver(string visitKey)
    {
        var visit = new ContractRegistry.DeliveryVisit { Fill = 1f, Key = visitKey };
        for (int i = 0; i < 20; i++)
        {
            ContractRegistry.OnDeliveryVisit(Supplier, Customer, Item, 2.0, visit);
        }
    }

    private static void VisitAggregation()
    {
        var oneTruck = Seed(10.0);
        Deliver("v:77");
        Check("delivery visits: 20 cargo of one truck = one full delivery (+0.6), Delivered=1",
            Near(oneTruck.Satisfaction, 50.6f) && oneTruck.Delivered == 1);

        var twoVisits = Seed(10.0);
        Deliver("v:77");
        ContractRegistry.NowProvider = () => 20.0;
        Deliver("v:77");
        Check("delivery visits: two visits of the same truck = two gains (+1.2), Delivered=2",
            Near(twoVisits.Satisfaction, 51.2f) && twoVisits.Delivered == 2 && twoVisits.VisitDays.Count == 2);

        var twoTrucks = Seed(10.0);
        Deliver("v:77");
        Deliver("v:78");
        Check("delivery visits: a second truck gives a second gain (rhythm bonus +0.8)",
            Near(twoTrucks.Satisfaction, 51.4f) && twoTrucks.Delivered == 2 && twoTrucks.VisitDays.Count == 1);

        var warehouse = Seed(10.0);
        Deliver("s:42");
        Check("delivery visits: warehouse source with 20 cargo = one delivery (+0.6)",
            Near(warehouse.Satisfaction, 50.6f) && warehouse.Delivered == 1);

        var manyVisits = Seed(10.0);
        for (int i = 0; i < 30; i++)
        {
            ContractRegistry.OnDeliveryVisit(Supplier, Customer, Item, 2.0,
                new ContractRegistry.DeliveryVisit { Fill = 1f, Key = "v:" + (100 + i) });
        }
        Check("delivery visits: daily cap 12 still applies across visits, Delivered counts visits",
            Near(manyVisits.Satisfaction, 62f) && manyVisits.Delivered == 30);

        var quarter = Seed(10.0);
        ContractRegistry.OnDeliveryVisit(Supplier, Customer, Item, 2.0,
            new ContractRegistry.DeliveryVisit { Fill = 0.1f, Key = "v:88" });
        Check("delivery visits: almost-empty first visit gives a quarter and sets the reason",
            Near(quarter.Satisfaction, 50.15f) && quarter.LastReason == "empty_trucks");

        ContractRegistry.ResetForTest();
    }

    private static void FirstDeliveryAfterSign()
    {
        ContractRegistry.ResetForTest();
        CompanyRegistry.LoadFrom(new List<CompanyRecord>
        {
            new CompanyRecord { Guid = Supplier, IsMain = true },
            new CompanyRecord { Guid = Customer }
        }, new List<PlayerBinding>(), "separate");
        double clock = 100.0;
        ContractRegistry.NowProvider = () => clock;
        // Эта поставка нужна только для права подписать; сам контракт ещё не действует.
        ContractRegistry.OnDelivery(Supplier, Customer, Item, 1.0, 1f);
        bool signed = ContractRegistry.TrySign(Supplier, Customer, Item, out _);
        var contract = ContractRegistry.ActiveFor(Customer, Item);
        Check("quick start: supplier signs after a real delivery", signed && contract != null);
        clock = 101.0;
        ContractRegistry.OnDelivery(Supplier, Customer, Item, 1.0, 1f);
        Check("quick start: first delivery within 6 days gets the rhythm bonus",
            contract != null && Near(contract.Satisfaction, 50.8f));
        clock = 110.0;
        ContractRegistry.OnDelivery(Supplier, Customer, Item, 1.0, 1f);
        Check("quick start: a later delivery does not get the start bonus",
            contract != null && Near(contract.Satisfaction, 51.4f));
        ContractRegistry.ResetForTest();
    }

    private static void Blocking()
    {
        Seed(10.0);
        Check("blocking: active contract blocks another supplier",
            ContractRegistry.IsBlocked(Customer, Item, "other"));
        Check("blocking: contract supplier is not blocked",
            !ContractRegistry.IsBlocked(Customer, Item, Supplier));
        Check("blocking: customer's own delivery is not blocked",
            !ContractRegistry.IsBlocked(Customer, Item, Customer));
        ContractRegistry.ResetForTest();
    }

    private static void Schedule()
    {
        // обычный ритм — раз в сутки; пауза 1.5 суток ещё не сбой, 3 суток — сбой
        var contract = Seed(5.5, 50f, 4.0, 0, 1, 2, 3, 4);
        ContractRegistry.TickHost();
        Check("schedule: pause shorter than twice the rhythm is not a failure",
            Near(contract.Satisfaction, 50f) && !contract.ScheduleFailed);

        contract = Seed(7.0, 50f, 4.0, 0, 1, 2, 3, 4);
        contract.LastEvalAt = 6.0;
        ContractRegistry.TickHost();
        Check("schedule: pause twice the rhythm costs -3 once, with the reason",
            Near(contract.Satisfaction, 47f) && contract.ScheduleFailed && contract.LastReason == "schedule");

        // следующие сутки: -3 повторно не берётся, но паузе больше 3 суток уже положено -4/сутки
        double clock = 8.1;
        ContractRegistry.NowProvider = () => clock;
        ContractRegistry.TickHost();
        Check("schedule: no second -3, the usual gap loss applies after 3 days",
            Near(contract.Satisfaction, 47f - 4f * 1.1f) && contract.LastReason == "gap");

        // без истории визитов сбой графика не определяется
        var fresh = Seed(7.0, 50f, 4.0);
        fresh.LastEvalAt = 6.0;
        ContractRegistry.TickHost();
        Check("schedule: no failure without rhythm history", Near(fresh.Satisfaction, 50f));
    }

    private static void Stock()
    {
        var low = Seed(4.0, 50f, 3.5, 0, 1, 2, 3);
        low.LastEvalAt = 3.0;
        ContractRegistry.StockProvider = (guid, item) => 0.05f;
        ContractRegistry.TickHost();
        Check("stock: almost empty customer warehouse costs -2/day", Near(low.Satisfaction, 48f) && low.LastReason == "stock_low");

        var full = Seed(4.0, 50f, 3.5, 0, 1, 2, 3);
        full.LastEvalAt = 3.0;
        ContractRegistry.StockProvider = (guid, item) => 0.99f;
        ContractRegistry.TickHost();
        Check("stock: overfull customer warehouse costs -2/day", Near(full.Satisfaction, 48f) && full.LastReason == "stock_full");

        var ok = Seed(4.0, 50f, 3.5, 0, 1, 2, 3);
        ok.LastEvalAt = 3.0;
        ok.LastReason = "stock_low";
        ContractRegistry.StockProvider = (guid, item) => 0.5f;
        ContractRegistry.TickHost();
        Check("stock: normal level costs nothing and clears the stale reason",
            Near(ok.Satisfaction, 50f) && ok.LastReason == "delivery_ok");

        // нет поставок 4 суток: потеря -4, склад пуст -2: берётся наибольшая, а не сумма
        var both = Seed(8.0, 50f, 4.0, 0, 1, 2, 3, 4);
        both.LastEvalAt = 7.0;
        both.ScheduleFailed = true;
        ContractRegistry.StockProvider = (guid, item) => 0.0f;
        ContractRegistry.TickHost();
        Check("stock: gap loss and empty warehouse do not add up", Near(both.Satisfaction, 46f) && both.LastReason == "gap");

        var noWarehouse = Seed(4.0, 50f, 3.5, 0, 1, 2, 3);
        noWarehouse.LastEvalAt = 3.0;
        ContractRegistry.StockProvider = (guid, item) => null;
        ContractRegistry.TickHost();
        Check("stock: no warehouse for the item means the rule does not apply", Near(noWarehouse.Satisfaction, 50f));
    }







    // F036: Clear() обязан сносить кэш визитов (_unitVisit): дни прошлого мира больше
    // дней нового, отрицательная разница «now - LastAt <= VisitGapDays» проходила
    // проверку интервала и возвращала заполненность прошлого мира
    // Смена состава компаний: контракты и пары исчезнувших компаний аннулируются без неустойки
    private static void VanishedCompanies()
    {
        var kept = Seed(10.0);
        var gone = new ContractRecord
        {
            Id = 2,
            ItemId = 8,
            SupplierGuid = Supplier,
            CustomerGuid = "gone",
            SignedAt = 0.0,
            ExpiresAt = 1000.0,
            Satisfaction = 50f,
            LastDeliveryAt = 0.0,
            LastEvalAt = 10.0,
            Active = true
        };
        ContractRegistry.SeedForTest(gone);
        // пара «Заказчик|9» без действующего контракта — единственная, что должна остаться
        // предлагаемой: по паре «Заказчик|7» контракт уже есть
        ContractRegistry.OnDelivery(Supplier, Customer, Item, 1.0);
        ContractRegistry.OnDelivery(Supplier, Customer, 9, 1.0);
        ContractRegistry.OnDelivery(Supplier, "gone", 8, 1.0);
        CompanyRegistry.LoadFrom(new List<CompanyRecord>
        {
            new CompanyRecord { Guid = Supplier, IsMain = true },
            new CompanyRecord { Guid = Customer }
        }, new List<PlayerBinding>(), "separate");
        int annulled = ContractRegistry.AnnulForVanishedCompanies();
        Check("companies changed: only the contract of a gone company is annulled, without penalty",
            annulled == 1 && !gone.Active && gone.EndReason == "annulled" && kept.Active);
        var signable = ContractRegistry.SignableFor(Supplier);
        Check("companies changed: the pair of a gone company is not offered any more",
            signable.Count == 1 && signable[0].CustomerGuid == Customer && signable[0].ItemId == 9);
        Check("companies changed: signing with a gone company is refused",
            !ContractRegistry.TrySign(Supplier, "gone", 8, out var reason) && reason == "contract_not_deliverer");
        Check("companies changed: a second pass finds nothing to annul", ContractRegistry.AnnulForVanishedCompanies() == 0);
    }

    private static void VisitCache()
    {
        ContractRegistry.ResetForTest();
        // день 500: вторая доставка внутри интервала разгрузки держит Fill первой
        float first = ContractRegistry.VisitFill(9, 80, 100, 500.0);
        float duringUnload = ContractRegistry.VisitFill(9, 20, 100, 500.1);
        Check("visit fill: unloading interval keeps the first fill",
            Near(first, 0.8f) && Near(duringUnload, 0.8f));
        // смена мира: время нового мира меньше прошломирных LastAt
        ContractRegistry.Clear();
        float freshWorld = ContractRegistry.VisitFill(9, 20, 100, 0.5);
        Check("visit fill: Clear() resets the cache — fresh world computes fill anew",
            Near(freshWorld, 0.2f));
        ContractRegistry.ResetForTest();
    }

    private static void Check(string name, bool passed)
    {
        Console.WriteLine((passed ? "PASS " : "FAIL ") + name);
        if (!passed) _failed++;
    }
}
