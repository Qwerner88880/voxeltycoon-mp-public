using System;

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

    // Поток мода спит по часам прогона, но не дольше, чем просил, по настоящим: главный поток может ждать его самого
    public static void Sleep(int milliseconds)
    {
        if (milliseconds <= 0 || UnityEngine.Object.CurrentThreadIsMainThread())
        {
            System.Threading.Thread.Sleep(Math.Min(milliseconds, 1));
            return;
        }
        double until = Seconds + milliseconds / 1000.0;
        var real = System.Diagnostics.Stopwatch.StartNew();
        while (Seconds < until && real.ElapsedMilliseconds < milliseconds) System.Threading.Thread.Sleep(1);
    }
}
