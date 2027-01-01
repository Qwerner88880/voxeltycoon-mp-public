using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SimTest;

/// <summary>Сокращает запись провала: убирает куски событий, пока остаются тот же код ошибки и тот же объект.
/// Номера команд не меняются, негодная запись (INVALID_INPUT) за воспроизведение не считается.</summary>
internal static class Minimizer
{
    public const int MaxRuns = 2000;

    public static (InputHeader Header, List<Input> Inputs, int Runs) Shrink(SimCase simCase, InputHeader header, List<Input> inputs)
    {
        var first = CaseRunner.Run(simCase, header, inputs);
        if (first.Status != "failed")
        {
            throw new UsageException("the recording does not fail, nothing to shrink");
        }
        header = header with { Minimized = true, ExpectCode = first.Code, ExpectKey = first.Key };
        int runs = 1;
        bool StillFails(List<Input> candidate)
        {
            runs++;
            var result = CaseRunner.Run(simCase, header, candidate);
            return result.Status == "failed" && result.Code == first.Code && result.Key == first.Key;
        }
        if (!StillFails(inputs))
        {
            throw new UsageException($"{first.Code} {first.Key} belongs to the case itself, the general checks do not see it");
        }
        for (int piece = Math.Max(1, inputs.Count / 2); ; piece = Math.Max(1, piece / 2))
        {
            bool shorter = false;
            for (int from = 0; from < inputs.Count && runs < MaxRuns;)
            {
                var candidate = inputs.Where((_, index) => index < from || index >= from + piece).ToList();
                if (StillFails(candidate))
                {
                    inputs = candidate;
                    shorter = true;
                }
                else
                {
                    from += piece;
                }
            }
            if (runs >= MaxRuns || piece == 1 && !shorter)
            {
                return (header, inputs, runs);
            }
        }
    }

    public static int Run(string path, string directory, SortedDictionary<string, SimCase> cases)
    {
        var (header, inputs) = InputFile.Read(path);
        if (!cases.TryGetValue(header.Case, out var simCase))
        {
            throw new UsageException($"no case '{header.Case}'");
        }
        var (shortHeader, shortInputs, runs) = Shrink(simCase, header, inputs);
        Save(Path.Combine(directory, "inputs.jsonl"), shortHeader, shortInputs);
        Console.WriteLine($"{shortHeader.ExpectCode} {shortHeader.ExpectKey}: {inputs.Count} -> {shortInputs.Count} inputs, {runs} runs");
        return 0;
    }

    public static void Save(string path, InputHeader header, IEnumerable<Input> inputs)
    {
        using var file = Files.Create(path);
        file.WriteLine(InputFile.HeaderLine(header));
        foreach (var input in inputs)
        {
            file.WriteLine(input.ToLine());
        }
    }
}
