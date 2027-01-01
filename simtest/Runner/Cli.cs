using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace SimTest;

/// <summary>Неверный вызов: код выхода 2.</summary>
internal sealed class UsageException(string message) : Exception(message);

/// <summary>0 — всё прошло, 1 — провал, 2 — неверный вызов.</summary>
internal static class Cli
{
    private sealed class Options
    {
        public bool List;

        public string Case;

        public string Suite;

        public string Replay;

        public string Minimize;

        public string Out;

        public long Seed = 12345;

        public int Steps;

        public int Guests;

        public long StopAt;
    }

    public static int Run(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        try
        {
            return Execute(Parse(args));
        }
        catch (Exception ex) when (ex is UsageException or FileNotFoundException or DirectoryNotFoundException or System.Text.Json.JsonException)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }

    private static Options Parse(string[] args)
    {
        var options = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string name = args[i];
            string Value() => ++i < args.Length ? args[i] : throw new UsageException($"{name} needs a value");
            long Number(long least) => long.TryParse(Value(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long number) && number >= least
                ? number : throw new UsageException($"{name} needs a number from {least}");
            switch (name)
            {
                case "--list": options.List = true; break;
                case "--case": options.Case = Value(); break;
                case "--suite": options.Suite = Value(); break;
                case "--replay": options.Replay = Value(); break;
                case "--minimize": options.Minimize = Value(); break;
                case "--out": options.Out = Value(); break;
                case "--seed": options.Seed = Number(long.MinValue); break;
                case "--steps": options.Steps = (int)Math.Min(Number(1), 10_000_000); break;
                case "--guests": options.Guests = (int)Number(1); break;
                case "--stop-at": options.StopAt = Number(1); break;
                default: throw new UsageException($"unknown parameter {name}");
            }
        }
        if (options.Guests > 26)
        {
            throw new UsageException("--guests: 26 at most");
        }
        int modes = new[] { options.List, options.Case != null, options.Suite != null, options.Replay != null, options.Minimize != null }.Count(on => on);
        return modes == 1 ? options : throw new UsageException("choose one of --list, --case, --suite, --replay, --minimize");
    }

    private static int Execute(Options options)
    {
        var cases = Registry.All();
        if (options.List)
        {
            foreach (var simCase in cases.Values)
            {
                Console.WriteLine(simCase.Name);
            }
            return 0;
        }
        if (options.Replay != null)
        {
            var (header, inputs) = InputFile.Read(options.Replay);
            return Report(CaseRunner.Run(Find(cases, header.Case), header, inputs, options.Out, options.StopAt), true) ? 0 : 1;
        }
        if (options.Minimize != null)
        {
            return Minimizer.Run(options.Minimize, options.Out ?? throw new UsageException("--minimize needs --out"), cases);
        }
        if (options.Case != null)
        {
            return Report(CaseRunner.Run(Find(cases, options.Case), Header(options.Case, options, 300, 2), null, options.Out, options.StopAt), true) ? 0 : 1;
        }
        return RunSuite(cases, options);
    }

    private static SimCase Find(SortedDictionary<string, SimCase> cases, string name)
    {
        return cases.TryGetValue(name, out var simCase) ? simCase : throw new UsageException($"no case '{name}', see --list");
    }

    private static InputHeader Header(string name, Options options, int steps, int guests) => new()
    {
        Case = name, Seed = options.Seed, Steps = options.Steps == 0 ? steps : options.Steps, Guests = options.Guests == 0 ? guests : options.Guests
    };

    private static int RunSuite(SortedDictionary<string, SimCase> cases, Options options)
    {
        var results = new List<CaseResult>();
        bool ok = true;
        void Add(string name, InputHeader header, string folder)
        {
            var result = CaseRunner.Run(cases[name], header, null, options.Out == null ? null : Path.Combine(options.Out, folder));
            results.Add(result);
            ok &= Report(result, false);
        }
        switch (options.Suite)
        {
            case "smoke":
                foreach (string name in cases.Keys)
                {
                    Add(name, Header(name, options, 300, 2), name);
                }
                // те же случаи в обратном порядке: ни один не должен зависеть от того, что запускали до него
                foreach (var first in results.ToArray().Reverse())
                {
                    var again = CaseRunner.Run(cases[first.Case], Header(first.Case, options, 300, 2));
                    if (again.TraceSha256 != first.TraceSha256 || again.Status != first.Status)
                    {
                        Console.WriteLine($"FAIL {first.Case}: another order of cases gives another trace");
                        ok = false;
                    }
                }
                break;
            case "regression":
                foreach (string name in cases.Keys.Where(name => name.StartsWith("fixture.", StringComparison.Ordinal)))
                {
                    Add(name, Header(name, options, 300, 2), name);
                }
                for (int i = 0; i < 10; i++)
                {
                    var header = Header(Registry.Random, options, 1000, 3);
                    header = header with { Seed = header.Seed + i };
                    Add(Registry.Random, header, $"{Registry.Random}-{header.Seed}");
                }
                break;
            case "soak":
                Add(Registry.Random, Header(Registry.Random, options, 10_000, 4), Registry.Random);
                break;
            default:
                throw new UsageException($"no suite '{options.Suite}': smoke, regression, soak");
        }
        if (options.Out != null)
        {
            Files.Write(Path.Combine(options.Out, "summary.json"), CaseRunner.ToJson(results));
        }
        int failed = results.Count(result => result.Status != "passed");
        Console.WriteLine($"SIMTEST {options.Suite}: {results.Count - failed} of {results.Count} passed, {results.Sum(result => result.Events)} events, "
            + $"{results.Sum(result => result.Checks)} checks");
        return ok && results.Count > 0 ? 0 : 1;
    }

    private static bool Report(CaseResult result, bool withCounters)
    {
        Console.WriteLine($"{result.Status.ToUpperInvariant(),-7} {result.Case} seed={result.Seed} inputs={result.Inputs} events={result.Events} "
            + $"checks={result.Checks} virtual={result.VirtualMs}ms");
        if (withCounters && result.Counters != null)
        {
            Console.WriteLine("  " + string.Join(", ", result.Counters.Select(pair => $"{pair.Key}={pair.Value}")));
        }
        if (result.Status == "failed")
        {
            Console.WriteLine($"  event {result.FailedAtEvent}: {result.Details}");
            foreach (string action in result.LastActions)
            {
                Console.WriteLine("    " + action);
            }
        }
        return result.Status != "failed";
    }
}
