using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using VoxelTycoonMP.Net;

namespace SimTest;

/// <summary>Проверки самих проверок и список всех команд протокола.</summary>
internal static class CheckCases
{
    public static IEnumerable<SimCase> All()
    {
        yield return new SimCase("checks.negative-controls", NegativeControls);
        yield return new SimCase("checks.minimize", Minimize);
        yield return new SimCase("coverage.commands", Commands);
    }

    private static List<Input> Script(params Input[] extra) =>
    [
        StreamCases.Company(1000),
        StreamCases.Connect("A", 11, 5),
        StreamCases.Connect("B", 12, 5),
        .. extra,
        StreamCases.Send(10, "A", 1, "spend", 100),
        StreamCases.Send(20, "B", 1, "cell", 4, 9)
    ];

    // Каждая порча обязана дать именно свой код и свой объект; правильная игра — ни одного
    private static void NegativeControls(CaseContext context)
    {
        Input Broken(string what) => new() { Event = "sabotage", Key = what };
        foreach (var (name, script, code, key) in new[]
        {
            ("nothing is wrong", Script(), null, null),
            ("double effect", Script(Broken("doubleEffect")), "DOUBLE_EFFECT", "A:1"),
            ("lost last answer", Script(new Input { Event = "drop", Guest = "B", OpSeq = 1, Kind = "ack", Occurrence = 1 }), "LOST_ANSWER", "B:1"),
            ("wrong balance", Script(Broken("wrongBalance")), "BALANCE", "company:1:money"),
            ("hidden cell", Script(Broken("hiddenCell")), "DIVERGED", "B:cell:-1")
        })
        {
            context.Record(new Input { Event = "control", Key = name });
            var result = CaseRunner.Run(new SimCase(name, inner => inner.Play(new ScriptSource(script))), context.Header);
            context.Trace.Write("control", ("name", name), ("code", result.Code), ("key", result.Key), ("event", result.FailedAtEvent));
            context.Same(code, result.Code, $"{name}: code");
            context.Same(key, result.Key, $"{name}: object");
            context.Check(code == null || result.FailedAtEvent > 0, name, "the event is known");
        }
    }

    // Длинная запись с одной порчей внутри обязана ужаться до нескольких событий с той же ошибкой
    private static void Minimize(CaseContext context)
    {
        var recorded = new List<Input>();
        var players = new RandomPlayers(context.Random, 200, 2);
        CaseRunner.Run(new SimCase("record", inner => inner.Play(new Recorder(players, recorded))), context.Header);
        recorded.Insert(recorded.Count / 2, new Input { Event = "sabotage", Key = "doubleEffect", AtMs = recorded[recorded.Count / 2].AtMs });
        var replay = new SimCase("replay", inner => inner.Play(new ScriptSource([])));
        var (header, inputs, runs) = Minimizer.Shrink(replay, context.Header, recorded);
        context.Trace.Write("minimized", ("from", recorded.Count), ("to", inputs.Count), ("runs", runs), ("code", header.ExpectCode), ("key", header.ExpectKey));
        context.Same("DOUBLE_EFFECT", header.ExpectCode, "code");
        context.Check(recorded.Count > 200 && inputs.Count <= 6, "size", $"{recorded.Count} -> {inputs.Count}");
        context.Check(inputs.All(input => input.Event != "send" || recorded.Contains(input)), "numbers", "commands keep their numbers");
    }

    private sealed class Recorder(IInputSource source, List<Input> into) : IInputSource
    {
        public long? NextAtMs => source.NextAtMs;

        public Input Take(SimWorld world)
        {
            var input = source.Take(world);
            into.Add(input);
            return input;
        }
    }

    private sealed record Handler(string File, string Call);

    /// <summary>Последняя партия на стенде, где хост применил эту команду гостя, и версия мода в ней.</summary>
    private sealed record Live(string Run, string Sha);

    private sealed record CommandRow(string Type, string From, string Permission, string[] Rules, Handler[] Handler, string[] Scenarios, Live Live, string[] Limits);

    /// <summary>Поток команд (повторы, номера) общий для всех типов, поэтому в таблице его нет. rules — случай здесь,
    /// handler — место в patchtest, где вызван настоящий обработчик, scenarios — готовый сценарий для игры: он
    /// говорит, чем проверять, а не что проверено; проверенное — live. Имена, стороны и права сверяются с настоящей таблицей мода.</summary>
    private static void Commands(CaseContext context)
    {
        string path = Path.Combine(Repository.Root, "simtest", "Coverage", "commands.json");
        var rows = JsonSerializer.Deserialize<CommandRow[]>(File.ReadAllText(path), InputFile.Options);
        var real = Enum.GetValues<MsgType>().Where(MessageClassification.IsCommand).Distinct().Select(type => type.ToString()).OrderBy(name => name, StringComparer.Ordinal);
        context.SameList(real, rows.Select(row => row.Type).OrderBy(name => name, StringComparer.Ordinal), "names");
        var cases = Registry.All();
        foreach (var row in rows)
        {
            var type = Enum.Parse<MsgType>(row.Type);
            context.Same(row.From, MessageClassification.DirectionOf(type).ToString(), $"{row.Type}: direction");
            context.Same(row.Permission, MessageClassification.PermissionOf(type).ToString(), $"{row.Type}: permission");
            context.Check(MessageClassification.AcceptedBy(type, receiverIsHost: true), row.Type, "the host takes it");
            context.Same(row.From == "Both", MessageClassification.AcceptedBy(type, receiverIsHost: false), $"{row.Type}: the guest takes it");
            foreach (string name in row.Rules)
            {
                context.Check(cases.ContainsKey(name), row.Type, $"no case {name}");
            }
            foreach (string scenario in row.Scenarios)
            {
                context.Check(File.Exists(Path.Combine(Repository.Root, "tools", "livetest", "scenarios", scenario + ".txt")), row.Type, $"no scenario {scenario}");
            }
            foreach (var handler in row.Handler)
            {
                string file = Path.Combine(Repository.Root, handler.File);
                context.Check(File.Exists(file) && File.ReadAllText(file).Contains(handler.Call, StringComparison.Ordinal), row.Type, $"{handler.File} has no {handler.Call}");
            }
        }
        foreach (var row in rows)
        {
            context.Check(row.Live == null || Regex.IsMatch(row.Live.Run, @"^\d{8}-\d{6}$") && Regex.IsMatch(row.Live.Sha, "^[0-9a-f]{7,40}$"), row.Type, "live: run and version");
            // у слоя без проверки обязана быть названа причина
            context.Check(row.Handler.Length > 0 && row.Live != null || row.Limits.Length > 0, row.Type, "no reason for the gap");
        }
        foreach (var (layer, count) in new[]
        {
            ("rules", rows.Count(row => row.Rules.Length > 0)),
            ("handler", rows.Count(row => row.Handler.Length > 0)),
            ("live", rows.Count(row => row.Live != null)),
            ("scenario", rows.Count(row => row.Scenarios.Length > 0))
        })
        {
            context.Trace.Write("layer", ("name", layer), ("commands", count), ("of", rows.Length));
        }
    }
}
