using System;
using System.Collections.Generic;

namespace VoxelTycoonMP;

/// <summary>Замена лога мода. Ошибка мода проваливает случай, если он её не ждал.</summary>
internal static class MpLog
{
    public static readonly List<string> Errors = new();

    public static void Info(string message)
    {
    }

    public static void Dbg(string message)
    {
    }

    public static void Error(string message) => Errors.Add(message);

    public static void Swallowed(string where, Exception ex) => Errors.Add($"{where}: {ex?.Message}");
}
