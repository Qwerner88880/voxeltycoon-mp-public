using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SimTest;

/// <summary>Все случаи по именам. Записи из Fixtures добавляются сами.</summary>
internal static class Registry
{
    public const string Random = "soak.random";

    public static SortedDictionary<string, SimCase> All()
    {
        var cases = new SortedDictionary<string, SimCase>(StringComparer.Ordinal);
        foreach (var group in new[] { RuntimeCases.All(), StreamCases.All(), SessionCases.All(), EconomyCases.All(), WorldCases.All(), CheckCases.All() })
        {
            foreach (var simCase in group)
            {
                cases.Add(simCase.Name, simCase);
            }
        }
        cases.Add(Random, new SimCase(Random, context => context.Play(new RandomPlayers(context.Random, context.Header.Steps, context.Header.Guests))));
        foreach (string path in Directory.GetFiles(Path.Combine(Repository.Root, "simtest", "Fixtures"), "*.jsonl"))
        {
            string name = "fixture." + Path.GetFileNameWithoutExtension(path);
            cases.Add(name, new SimCase(name, context => PlayFixture(context, path)));
        }
        return cases;
    }

    // Запись с ожидаемым провалом держит саму проверку: она обязана находить ту же ошибку
    private static void PlayFixture(CaseContext context, string path)
    {
        var (header, inputs) = InputFile.Read(path);
        try
        {
            context.Play(new ScriptSource(inputs));
        }
        catch (SimFailure failure) when (failure.Code == header.ExpectCode && failure.Key == header.ExpectKey)
        {
            context.Trace.Write("expected", ("code", failure.Code), ("key", failure.Key));
            return;
        }
        context.Check(header.ExpectCode == null, "fixture", $"{header.ExpectCode} {header.ExpectKey} did not happen");
        string answers = Path.ChangeExtension(path, ".answers.txt");
        if (File.Exists(answers))
        {
            var values = context.World.Host.Values.Where(pair => pair.Key != MinimalWorld.Loans(1)).OrderBy(pair => pair.Key, StringComparer.Ordinal);
            context.SameList(File.ReadAllLines(answers), context.World.Answers.Concat(values.Select(pair => $"{pair.Key}={pair.Value}")), "answers");
        }
    }
}
