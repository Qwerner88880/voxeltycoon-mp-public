using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace SimTest;

/// <summary>Случай: имя, тело и наборы, в которые он входит. ModErrors — сколько ошибок мода он вызывает намеренно.</summary>
internal sealed record SimCase(string Name, Action<CaseContext> Run, int ModErrors = 0);

internal static class CaseRunner
{
    private static readonly JsonSerializerOptions Options = new(InputFile.Options) { WriteIndented = true, IgnoreReadOnlyProperties = false };

    public static string ToJson(object value) => JsonSerializer.Serialize(value, Options).Replace("\r\n", "\n") + "\n";

    public static CaseResult Run(SimCase simCase, InputHeader header, IReadOnlyList<Input> recording = null, string directory = null, long stopAt = 0)
    {
        // OperationStreams статический: прежний случай не должен оставить ничего
        OperationStreams.OnWorldStarted();
        NetSession.Connected.Clear();
        MpLog.Errors.Clear();
        long started = Stopwatch.GetTimestamp();
        var context = new CaseContext(header, recording, directory, stopAt);
        var result = new CaseResult { Case = simCase.Name, Seed = header.Seed, Status = "passed" };
        try
        {
            simCase.Run(context);
            context.CheckWholeRecordingUsed();
            if (!context.Minimized && MpLog.Errors.Count != simCase.ModErrors)
            {
                throw new SimFailure("MOD_ERROR", $"{MpLog.Errors.Count} instead of {simCase.ModErrors}", string.Join(" | ", MpLog.Errors.Take(3)));
            }
        }
        catch (StopRequested)
        {
            result.Status = "stopped";
        }
        catch (Exception ex)
        {
            var failure = ex as SimFailure ?? new SimFailure("EXCEPTION", ex.GetType().Name, ex.ToString());
            result.Status = "failed";
            (result.Code, result.Key, result.Details) = (failure.Code, failure.Key, failure.Message);
            result.FailedAtEvent = context.Trace.Event;
            result.LastActions = context.Trace.Tail.ToArray();
        }
        finally
        {
            context.Close();
            OperationStreams.OnWorldStarted();
            NetSession.Connected.Clear();
            MpLog.Errors.Clear();
        }
        result.Events = context.Loop.Done;
        result.VirtualMs = context.Clock.NowMs;
        result.Inputs = context.Inputs;
        result.Checks = context.OwnChecks + (context.World?.Invariants.Checks ?? 0);
        result.Counters = context.World?.Counters;
        result.TraceSha256 = context.Trace.LastHash;
        if (directory != null)
        {
            string shown = Path.Combine(directory, "inputs.jsonl").Replace('\\', '/');
            result.Replay = $"dotnet run --project simtest/SimTest.csproj -c Release -- --replay {shown}";
            Files.Write(Path.Combine(directory, "result.json"), ToJson(result));
            Files.Write(Path.Combine(directory, "run.json"), ToJson(RunInfo.Of(header)));
            Files.Write(Path.Combine(directory, "timing.json"), ToJson(new
            {
                Milliseconds = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                PeakMemoryMb = Process.GetCurrentProcess().PeakWorkingSet64 / 1_048_576
            }));
            if (result.Status == "stopped")
            {
                Files.Write(Path.Combine(directory, "state.json"), context.StateText());
            }
        }
        return result;
    }
}

/// <summary>На чём запускали: коммит, правки поверх него, среда.</summary>
internal static class RunInfo
{
    private static readonly Lazy<(string Sha, bool? Dirty)> Commit = new(() =>
    {
        string sha = Git("rev-parse HEAD");
        return (sha ?? "unknown", sha == null ? null : Git("status --porcelain") != "");
    });

    public static object Of(InputHeader header) => new
    {
        Commit.Value.Sha,
        UncommittedChanges = Commit.Value.Dirty,
        Runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
        Os = Environment.OSVersion.Platform.ToString(),
        Parameters = header
    };

    private static string Git(string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("git", arguments)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Repository.Root
            });
            string output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return process.ExitCode == 0 ? output : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
}

internal static class Repository
{
    public static readonly string Root = Find();

    private static string Find()
    {
        string directory = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(directory, "version.json")))
        {
            directory = Path.GetDirectoryName(directory) ?? throw new FileNotFoundException("version.json");
        }
        return directory;
    }
}
