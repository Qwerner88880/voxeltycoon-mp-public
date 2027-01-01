using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimTest;

/// <summary>Одно внешнее событие: действие игрока, сбой связи или число, поданное классу мода. Решений мода здесь нет.</summary>
internal sealed record Input
{
    public long Index { get; init; }

    public long AtMs { get; init; }

    public string Event { get; init; }

    public string Guest { get; init; }

    public int Peer { get; init; }

    public string Session { get; init; }

    public string Owner { get; init; }

    public int Company { get; init; }

    public long DelayMs { get; init; }

    public long OpSeq { get; init; }

    public string Op { get; init; }

    public long Amount { get; init; }

    public int Cell { get; init; }

    public string Kind { get; init; }

    public int Occurrence { get; init; }

    public bool Optional { get; init; }

    public string Key { get; init; }

    public Command Command => new(Op, Amount, Cell);

    public string ToLine() => JsonSerializer.Serialize(this, InputFile.Options);
}

/// <summary>Первая строка записи: чем её сыграть и чем она обязана кончиться.</summary>
internal sealed record InputHeader
{
    public int V { get; init; } = 1;

    public string Case { get; init; }

    public long Seed { get; init; }

    public int Steps { get; init; }

    public int Guests { get; init; }

    public int Rng { get; init; } = SimRandom.Version;

    public bool Minimized { get; init; }

    public string ExpectCode { get; init; }

    public string ExpectKey { get; init; }

    public string Note { get; init; }
}

internal static class InputFile
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        IgnoreReadOnlyProperties = true, // Command собирается из других полей
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static (InputHeader Header, List<Input> Inputs) Read(string path)
    {
        InputHeader header = null;
        var inputs = new List<Input>();
        foreach (string line in System.IO.File.ReadLines(path))
        {
            if (line.Length == 0)
            {
                continue;
            }
            if (header == null)
            {
                header = JsonSerializer.Deserialize<InputHeader>(line, Options);
                continue;
            }
            inputs.Add(JsonSerializer.Deserialize<Input>(line, Options));
        }
        if (header?.Case == null || header.V != 1 || header.Rng != SimRandom.Version)
        {
            throw new UsageException($"{path}: not a recording of this version");
        }
        return (header, inputs);
    }

    public static string HeaderLine(InputHeader header) => JsonSerializer.Serialize(header, Options);
}
