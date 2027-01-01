using System.Collections.Generic;
using System.Linq;
using VoxelTycoonMP;

namespace SimTest;

/// <summary>Правила займа и контракта настоящие. Расход 80 из 100 — правило модели: оно проверяет стенд и потоки,
/// а не покупки в игре.</summary>
internal static class EconomyCases
{
    public static IEnumerable<SimCase> All()
    {
        yield return new SimCase("money.last-balance", LastBalance);
        yield return new SimCase("money.last-balance-other-order", LastBalanceOtherOrder);
        yield return new SimCase("loan.repay-boundary", RepayBoundary);
        yield return new SimCase("loan.two-guests", LoanTwoGuests);
        yield return new SimCase("contract.math", Contract);
    }

    // Один остаток на двоих: проходит первый, ответ ему потерян, он переподключается и повторяет
    private static Input[] TwoSpend(string first, string second) =>
    [
        StreamCases.Company(100),
        StreamCases.Connect("A", 11, 5),
        StreamCases.Connect("B", 12, 5),
        new Input { Event = "drop", Guest = first, OpSeq = 1, Kind = "ack", Occurrence = 1 },
        StreamCases.Send(20, first, 1, "spend", 80),
        StreamCases.Send(21, second, 1, "spend", 80),
        new Input { AtMs = 40, Event = "repeat", Guest = first, OpSeq = 1 },
        new Input { AtMs = 42, Event = "disconnect", Guest = first },
        new Input { AtMs = 60, Event = "reconnect", Guest = first, Peer = 31 },
        new Input { AtMs = 90, Event = "probe", Guest = second, OpSeq = 1, Op = "spend", Amount = 80 }
    ];

    private static void LastBalance(CaseContext context) => LastBalance(context, "A", "B");

    private static void LastBalanceOtherOrder(CaseContext context) => LastBalance(context, "B", "A");

    private static void LastBalance(CaseContext context, string first, string second)
    {
        var world = context.Play(TwoSpend(first, second));
        if (context.Minimized)
        {
            return;
        }
        context.Same(20L, world.Host.Get(MinimalWorld.Money(1)), "money");
        context.SameList(new[] { $"{first} 1 ok 1", $"{second} 1 rejected 1", $"{first} 1 ok 1", $"{second} 1 rejected 1" }, world.Answers, "answers of the host");
    }

    private static void RepayBoundary(CaseContext context)
    {
        void Repay(int count, int loans, double money, bool allowed) =>
            context.Same(allowed, LoanRules.ValidateRepay(count, loans, money, 100) == null, $"repay {count} of {loans} with {money}");
        void Borrow(int count, int loans, bool allowed) =>
            context.Same(allowed, LoanRules.ValidateBorrow(count, loans, 10) == null, $"borrow {count} with {loans} of 10");
        Repay(2, 2, 199, false);
        Repay(2, 2, 200, true);
        Repay(0, 2, 200, false);
        Repay(3, 2, 1000, false);
        Repay(1, 0, 1000, false);
        Borrow(1, 9, true);
        Borrow(1, 10, false);
        Borrow(10, 0, true);
        Borrow(11, 0, false);
        Borrow(0, 0, false);
        Borrow(int.MaxValue, 1, false);
    }

    private static void LoanTwoGuests(CaseContext context)
    {
        var world = context.Play(
            StreamCases.Company(0),
            StreamCases.Connect("A", 11),
            StreamCases.Connect("B", 12),
            StreamCases.Send(1, "A", 1, "borrow", 9),
            StreamCases.Send(2, "B", 1, "borrow", 2),
            StreamCases.Send(3, "B", 2, "borrow", 1),
            StreamCases.Send(4, "A", 2, "spend", 901),
            StreamCases.Send(5, "A", 3, "repay", 6),
            StreamCases.Send(6, "B", 3, "repay", 5),
            StreamCases.Send(7, "B", 4, "repay", 4));
        if (context.Minimized)
        {
            return;
        }
        // A взял 9, B — десятый; 901 потрачено из 1000, на возврат осталось 99
        context.SameList(new[] { "A 1 ok 1", "B 1 rejected 1", "B 2 ok 2", "A 2 ok 3", "A 3 rejected 3", "B 3 rejected 3", "B 4 rejected 3" }, world.Answers, "answers");
        context.Same(99L, world.Host.Get(MinimalWorld.Money(1)), "money");
        context.Same(10L, world.Host.Get(MinimalWorld.Loans(1)), "loans");
    }

    private static void Contract(CaseContext context)
    {
        foreach (var (fill, factor) in new[] { (0f, 0.25f), (0.39f, 0.25f), (0.40f, 0.5f), (0.74f, 0.5f), (0.75f, 1f), (1f, 1f) })
        {
            context.Same(factor, ContractMath.FillFactor(fill), $"fill {fill}");
        }
        context.Same(0.0, ContractMath.TypicalInterval(new double[] { 1, 2, 3 }), "three visits are too few");
        context.Same(2.0, ContractMath.TypicalInterval(new double[] { 0, 1, 3, 13 }), "middle of 1, 2, 10");
        context.Same(3.0, ContractMath.TypicalInterval(new double[] { 0, 1, 3, 7, 17 }), "middle of 1, 2, 4, 10");
        context.Same(1.0, ContractMath.ScheduleFailureThreshold(0.3), "never shorter than a day");
        context.Same(6.0, ContractMath.ScheduleFailureThreshold(3), "twice the usual pause");
    }
}
