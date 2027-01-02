using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SimTest;

/// <summary>Всё, что нужно одному случаю: свои часы, очередь, запись и генератор.</summary>
internal sealed class CaseContext
{
    private readonly IReadOnlyList<Input> _recording;

    private readonly StreamWriter _inputs;

    public CaseContext(InputHeader header, IReadOnlyList<Input> recording, string directory, long stopAt)
    {
        Header = header;
        Directory = directory;
        _recording = recording;
        Trace = new Trace(directory == null ? null : Path.Combine(directory, "trace.jsonl"));
        Loop = new EventLoop(Clock, Trace) { StopAt = stopAt };
        Random = new SimRandom(unchecked((ulong)header.Seed));
        if (directory != null)
        {
            _inputs = Files.Create(Path.Combine(directory, "inputs.jsonl"));
            _inputs.WriteLine(InputFile.HeaderLine(header));
        }
    }

    public InputHeader Header { get; }

    /// <summary>Куда случай пишет свои файлы; null — никуда.</summary>
    public string Directory { get; }

    public VirtualClock Clock { get; } = new();

    public Trace Trace { get; }

    public EventLoop Loop { get; }

    public SimRandom Random { get; }

    public SimWorld World { get; private set; }

    public long Inputs { get; private set; }

    public long OwnChecks { get; private set; }

    /// <summary>Вести список того, что дошло до хоста (SimWorld.HostScript).</summary>
    public bool KeepHostScript { get; set; }

    /// <summary>Сокращённая запись проверяется только общими правилами: ожидания самого случая написаны под полную.</summary>
    public bool Minimized => Header.Minimized;

    public void Check(bool ok, string key, string details)
    {
        OwnChecks++;
        if (!ok)
        {
            throw new SimFailure("EXPECTATION", key, details);
        }
    }

    public void Same<T>(T expected, T actual, string key)
    {
        Trace.Write("check", ("key", key), ("value", $"{actual}"));
        Check(EqualityComparer<T>.Default.Equals(expected, actual), key, $"expected {expected}, got {actual}");
    }

    public void SameList(IEnumerable<string> expected, IEnumerable<string> actual, string key)
    {
        Same(string.Join("; ", expected), string.Join("; ", actual), key);
    }

    /// <summary>Записать внешнее событие. При повторе записи оно обязано быть таким же.</summary>
    public Input Record(Input input)
    {
        input = input with { Index = ++Inputs };
        if (_recording != null)
        {
            var recorded = Inputs <= _recording.Count ? _recording[(int)Inputs - 1] : null;
            if (input with { Index = 0 } != (recorded == null ? null : recorded with { Index = 0 }))
            {
                throw new SimFailure("REPLAY_DIVERGED", $"input {Inputs}", $"recorded {recorded?.ToLine() ?? "nothing"}, now {input.ToLine()}");
            }
        }
        _inputs?.WriteLine(input.ToLine());
        return input;
    }

    /// <summary>Сыграть события в мире с хостом и гостями; при повторе — записанные вместо своих.</summary>
    public SimWorld Play(IInputSource source, long settleMs = 20_000)
    {
        if (_recording != null)
        {
            source = new ScriptSource(_recording);
        }
        World = new SimWorld(Clock, Loop, Trace) { HostScript = KeepHostScript ? [] : null };
        while (source.NextAtMs is long at)
        {
            Loop.After(Math.Max(0, at - Clock.NowMs), "input", () => World.Do(Record(source.Take(World))));
            Loop.RunUntil(Math.Max(at, Clock.NowMs));
        }
        World.Settle(settleMs);
        return World;
    }

    public SimWorld Play(params Input[] script) => Play(new ScriptSource(script));

    public void CheckWholeRecordingUsed()
    {
        if (_recording != null && Inputs != _recording.Count)
        {
            throw new SimFailure("REPLAY_DIVERGED", $"input {Inputs + 1}", $"{_recording.Count} recorded, {Inputs} used");
        }
    }

    public void Close()
    {
        Trace.Dispose();
        _inputs?.Dispose();
    }

    public string StateText()
    {
        if (World == null)
        {
            return "{}";
        }
        var sides = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["host"] = World.Host.Values.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToDictionary(pair => pair.Key, pair => pair.Value)
        };
        foreach (var guest in World.Guests.Values)
        {
            sides["guest " + guest.Name] = new
            {
                guest.WorldSeq,
                Waiting = guest.Waiting.Keys.ToArray(),
                Values = guest.Values.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToDictionary(pair => pair.Key, pair => pair.Value)
            };
        }
        return CaseRunner.ToJson(sides);
    }
}
