using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace SimGame.Engine;

// Куда ушло время: сколько занял каждый компонент игры, без вложенных. Включается --costs <файл>
public static class Costs
{
    private static readonly Dictionary<string, (long Ticks, int Calls)> All = new();
    private static long _inner;

    public static bool On;

    public static void Measure(string name, Action work)
    {
        if (!On)
        {
            work();
            return;
        }
        long outer = _inner, began = Stopwatch.GetTimestamp();
        _inner = 0;
        try
        {
            work();
        }
        finally
        {
            long took = Stopwatch.GetTimestamp() - began;
            All.TryGetValue(name, out var sum);
            All[name] = (sum.Ticks + took - _inner, sum.Calls + 1);
            _inner = outer + took;
        }
    }

    private static readonly Stack<(long Outer, long Began)> Open = new();

    // то же для метода игры, обёрнутого Harmony
    public static void Enter()
    {
        Open.Push((_inner, Stopwatch.GetTimestamp()));
        _inner = 0;
    }

    public static void Exit(string name)
    {
        var (outer, began) = Open.Pop();
        long took = Stopwatch.GetTimestamp() - began;
        All.TryGetValue(name, out var sum);
        All[name] = (sum.Ticks + took - _inner, sum.Calls + 1);
        _inner = outer + took;
    }

    // с этого места счёт начинается заново: загрузка отдельно, игра отдельно
    public static void Report(string file, string title)
    {
        double second = Stopwatch.Frequency;
        File.AppendAllLines(file, new[] { $"== {title}: {All.Values.Sum(v => v.Ticks) / second:0.0} s" }
            .Concat(All.OrderByDescending(p => p.Value.Ticks).Take(40).Select(p => $"{p.Value.Ticks / second,8:0.00} s {p.Value.Calls,8} {p.Key}")));
        All.Clear();
    }
}
