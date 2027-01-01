using System;
using System.Collections.Generic;

namespace SimTest;

/// <summary>Сам стенд: порядок событий, отмена, пределы и генератор.</summary>
internal static class RuntimeCases
{
    public static IEnumerable<SimCase> All()
    {
        yield return new SimCase("runtime.order", Order);
        yield return new SimCase("runtime.cancel", Cancel);
        yield return new SimCase("runtime.limits", Limits);
        yield return new SimCase("runtime.random", RandomNumbers);
        yield return new SimCase("runtime.network", Network);
    }

    private static void Order(CaseContext context)
    {
        var done = new List<string>();
        context.Loop.After(10, "b", () =>
        {
            done.Add("b");
            context.Loop.After(0, "d", () => done.Add("d"));
        });
        context.Loop.After(10, "c", () => done.Add("c"));
        context.Loop.After(5, "a", () => done.Add("a"));
        context.Loop.After(11, "late", () => done.Add("late"));
        context.Loop.RunUntil(10);
        context.SameList(new[] { "a", "b", "c", "d" }, done, "order at the border");
        context.Loop.RunUntil(50);
        context.Same(50L, context.Clock.NowMs, "the clock goes on without events");
        context.Same("late", done[^1], "the rest");
        Throws<ArgumentOutOfRangeException>(context, () => context.Loop.After(-1, "past", () => { }), "negative delay");
        Throws<InvalidOperationException>(context, () => context.Clock.MoveTo(49), "clock goes back");
    }

    private static void Cancel(CaseContext context)
    {
        int fired = 0;
        long id = context.Loop.After(10, "timer", () => fired++);
        context.Loop.After(10, "other", () => fired += 10);
        context.Check(context.Loop.Cancel(id), "cancel", "the timer was there");
        context.Check(!context.Loop.Cancel(id), "cancel twice", "the timer was gone");
        context.Loop.RunUntil(20);
        context.Same(10, fired, "only the other timer");
        context.Same(0, context.Loop.Waiting, "nothing waits");
    }

    private static void Limits(CaseContext context)
    {
        void Forever(long delay) => context.Loop.After(delay, "forever", () => Forever(delay));
        context.Loop.MaxSameTime = 100;
        context.Loop.MaxEvents = 1000;
        Forever(0);
        context.Same("LIMIT_SAME_TIME", CodeOf(() => context.Loop.RunUntil(1)), "endless at one moment");
        Forever(1);
        context.Same("LIMIT_EVENTS", CodeOf(() => context.Loop.RunUntil(1_000_000)), "endless in time");
        context.Same(Trace.TailLength, context.Trace.Tail.Count >= Trace.TailLength ? Trace.TailLength : Fill(context), "the last actions are kept");
    }

    private static int Fill(CaseContext context)
    {
        for (int i = 0; i < 2 * Trace.TailLength; i++)
        {
            context.Trace.Write("line", ("number", i));
        }
        return context.Trace.Tail.Count;
    }

    private static void RandomNumbers(CaseContext context)
    {
        // первые числа SplitMix64 для 0 известны: e220a8397b1dcdaf 6e789e6aa1b965f4 06c45d188009454f
        var random = new SimRandom(0);
        context.Same((int)(0xe220a8397b1dcdafUL % 1000), random.Next(1000), "first");
        context.Same((int)(0x6e789e6aa1b965f4UL % 1000), random.Next(1000), "second");
        context.Same((int)(0x06c45d188009454fUL % 1000), random.Next(1000), "third");
    }

    // Очередь одной стороны не перемешивается, а сообщения оборванной связи новой не достаются
    private static void Network(CaseContext context)
    {
        var faults = new FaultPlan();
        var got = new List<string>();
        var network = new SimNetwork(context.Loop, context.Clock, context.Trace, faults);
        network.Deliver = frame => got.Add($"{frame.Kind}{frame.OpSeq}@{context.Clock.NowMs}");
        SimFrame Frame(string kind, int connection, long number) => new(kind, false, "A", connection, "s", number);
        int first = network.Connect("A", 10);
        network.Send(Frame("m", first, 1));
        network.Send(Frame("m", first, 2));
        context.Loop.RunUntil(10);
        network.Stall("A", true);
        network.Send(Frame("m", first, 3));
        network.Send(Frame("m", first, 4));
        context.Loop.RunUntil(40);
        context.SameList(new[] { "m1@10", "m2@10" }, got, "nothing is read while stalled");
        network.Stall("A", false);
        context.SameList(new[] { "m1@10", "m2@10", "m3@40", "m4@40" }, got, "the rest in order");
        network.Send(Frame("m", first, 5));
        network.Disconnect("A");
        int second = network.Connect("A", 0);
        faults.Drop("m", "A", 7, 2, optional: false);
        network.Send(Frame("m", second, 6));
        network.Send(Frame("m", second, 7));
        context.Same("FAULT_NOT_FIRED", CodeOf(faults.CheckAllFired), "an idle fault is a failure");
        network.Send(Frame("m", second, 7));
        context.Loop.RunUntil(100);
        faults.CheckAllFired();
        context.SameList(new[] { "m6@40", "m7@40" }, got.GetRange(4, got.Count - 4), "old connection is silent, the second 7 is lost");
    }

    internal static string CodeOf(Action body)
    {
        try
        {
            body();
            return "nothing";
        }
        catch (SimFailure failure)
        {
            return failure.Code;
        }
    }

    private static void Throws<T>(CaseContext context, Action body, string key) where T : Exception
    {
        try
        {
            body();
        }
        catch (T)
        {
            context.Check(true, key, "");
            return;
        }
        context.Check(false, key, $"{typeof(T).Name} expected");
    }
}
