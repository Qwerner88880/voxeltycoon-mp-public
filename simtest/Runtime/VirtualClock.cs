using System;

namespace SimTest;

/// <summary>Время симуляции. Идёт только вперёд и не зависит от скорости компьютера.</summary>
internal sealed class VirtualClock
{
    public long NowMs { get; private set; }

    public double Seconds => NowMs / 1000.0;

    public float SecondsF => NowMs / 1000f;

    public void MoveTo(long ms)
    {
        if (ms < NowMs)
        {
            throw new InvalidOperationException($"the clock cannot go back from {NowMs} to {ms}");
        }
        NowMs = ms;
    }
}
