using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace HostTest;

internal static class Program
{
    // Наборы целиком без игры — списком; части больших наборов (*.NoGame.cs) находятся сами
    // по методу RunWithoutGame: новую часть не нужно никуда вписывать.
    private static List<(string Name, Func<int> Run)> Suites()
    {
        var suites = new List<(string Name, Func<int> Run)>
        {
            (nameof(PatchTest.ModFieldTests), PatchTest.ModFieldTests.Run),
            (nameof(PatchTest.LanWarningTests), PatchTest.LanWarningTests.Run)
        };
        foreach (Type type in typeof(Program).Assembly.GetTypes().OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            MethodInfo run = type.GetMethod("RunWithoutGame", BindingFlags.Public | BindingFlags.Static);
            if (run != null)
            {
                suites.Add((type.Name, run.CreateDelegate<Func<int>>()));
            }
        }
        return suites;
    }

    private static int Main()
    {
        int failedSuites = 0;
        var suites = Suites();
        foreach (var (name, run) in suites)
        {
            Console.WriteLine($"=== {name} ===");
            int failures;
            try
            {
                failures = run();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  FAIL  {name}: {ex}");
                failures = 1;
            }
            if (failures != 0)
            {
                failedSuites++;
            }
        }
        Console.WriteLine(failedSuites == 0
            ? $"=== HOST TESTS PASSED ({suites.Count}) ==="
            : $"=== HOST TESTS FAILED: {failedSuites} of {suites.Count} ===");
        return failedSuites == 0 ? 0 : 1;
    }
}
