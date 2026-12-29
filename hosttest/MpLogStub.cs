using System;

namespace VoxelTycoonMP;

/// <summary>Замена лога мода: настоящий пишет через Unity. Здесь строки идут в вывод проверки.</summary>
internal static class MpLog
{
    public static void Info(string message) => Console.WriteLine($"  log   {message}");

    public static void Dbg(string message)
    {
    }

    public static void Error(string message) => Console.WriteLine($"  log   ERROR {message}");

    public static void Swallowed(string where, Exception ex) => Console.WriteLine($"  log   SWALLOWED {where}: {ex?.Message}");
}
