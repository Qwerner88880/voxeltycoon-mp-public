using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace SimGame;

// Где уходит время: раз в 5 мс смотрит, что делает главный поток, и считает методы. Включается --profile <файл>
internal static class Sampler
{
    private static readonly MethodInfo All = typeof(Thread).GetMethod("Mono_GetStackTraces", BindingFlags.Static | BindingFlags.NonPublic);
    private static readonly Dictionary<string, int> Inside = new(), Self = new();
    private static int _taken;

    public static void Start(string file)
    {
        var game = Thread.CurrentThread;
        new Thread(() =>
        {
            var saved = Stopwatch.StartNew();
            while (true)
            {
                Thread.Sleep(5);
                if (!((Dictionary<Thread, StackTrace>)All.Invoke(null, null)).TryGetValue(game, out var stack)) continue;
                _taken++;
                // если игра упадёт вместе со средой, останется след, где она была
                File.WriteAllText(file + ".last", stack.ToString());
                var names = (stack.GetFrames() ?? new StackFrame[0]).Select(f => f.GetMethod()).Where(m => m != null).Select(m => m.DeclaringType?.Name + "." + m.Name).ToArray();
                if (names.Length > 0) Count(Self, names[0]);
                foreach (string name in names.Distinct()) Count(Inside, name);
                if (saved.Elapsed.TotalSeconds < 3) continue;
                saved.Restart();
                File.WriteAllLines(file, new[] { $"{_taken} samples; itself:" }.Concat(Top(Self, 25)).Concat(new[] { "inside:" }).Concat(Top(Inside, 70)));
            }
        }) { IsBackground = true }.Start();
    }

    private static void Count(Dictionary<string, int> where, string name)
    {
        where.TryGetValue(name, out int count);
        where[name] = count + 1;
    }

    private static IEnumerable<string> Top(Dictionary<string, int> from, int count) =>
        from.OrderByDescending(p => p.Value).Take(count).Select(p => $"{100.0 * p.Value / _taken,6:0.0}% {p.Key}");
}
