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
}
