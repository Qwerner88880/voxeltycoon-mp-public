using System;
using System.Collections.Generic;
using System.Threading;

namespace SimGame.Engine;

// Часы и порты для мода. В копии мода для прогонов вызовы DateTime, Stopwatch и TickCount ведут сюда:
// время прогона идёт быстрее настоящего, и сроки мода должны идти вместе с ним. Часы у всех сторон общие
public static class Shifted
{
    public static DateTime Origin = new(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    public static double Offset;
    public static int Ports;

    private static double Seconds => Offset + Clock.Unscaled;

    public static DateTime UtcNow() => Origin.AddSeconds(Seconds);

    public static DateTime Now() => DateTime.SpecifyKind(UtcNow(), DateTimeKind.Local);

    public static long Timestamp() => (long)(Seconds * System.Diagnostics.Stopwatch.Frequency);

    public static int TickCount() => (int)(Seconds * 1000);

    // порты мода записаны в коде числами; у каждого прогона они свои, и прогоны идут рядом
    public static int Port(int port) => port + Ports;

    private sealed class Alarm
    {
        public double At;
        public readonly AutoResetEvent Bell = new(false);
    }

    private static readonly List<Alarm> Alarms = new();
    [ThreadStatic] private static Alarm _mine;

    // Линия задержки ждёт по часам прогона: кадр сети с задержкой 40 мс приходит через 40 мс игры. По настоящим часам за это
    // время проходило полсекунды игры. Дольше, чем просили, по настоящим часам тоже не ждём: игра может стоять
    public static bool Wait(ManualResetEventSlim wake, int milliseconds)
    {
        if (milliseconds <= 0) return wake.Wait(milliseconds);
        var alarm = _mine ??= new Alarm();
        alarm.At = Seconds + milliseconds / 1000.0;
        lock (Alarms) Alarms.Add(alarm);
        if (Seconds < alarm.At) WaitHandle.WaitAny(new[] { wake.WaitHandle, alarm.Bell }, milliseconds);
        lock (Alarms) Alarms.Remove(alarm);
        return wake.IsSet;
    }

    // каждый кадр, сразу после того как часы пошли
    internal static void Ring()
    {
        if (Alarms.Count == 0) return;
        lock (Alarms)
        {
            foreach (var alarm in Alarms) if (Seconds >= alarm.At) alarm.Bell.Set();
        }
    }

    // Поток мода спит по часам прогона, но не дольше, чем просил, по настоящим: главный поток может ждать его самого
    public static void Sleep(int milliseconds)
    {
        if (milliseconds <= 0 || UnityEngine.Object.CurrentThreadIsMainThread())
        {
            System.Threading.Thread.Sleep(Math.Min(milliseconds, 1));
            return;
        }
        // миллисекунда короче кадра: будильник ставить незачем
        if (milliseconds == 1)
        {
            Thread.Sleep(1);
            return;
        }
        var alarm = _mine ??= new Alarm();
        alarm.At = Seconds + milliseconds / 1000.0;
        var real = System.Diagnostics.Stopwatch.StartNew();
        lock (Alarms) Alarms.Add(alarm);
        while (Seconds < alarm.At && real.ElapsedMilliseconds < milliseconds) alarm.Bell.WaitOne((int)Math.Max(1, milliseconds - real.ElapsedMilliseconds));
        lock (Alarms) Alarms.Remove(alarm);
    }
}
