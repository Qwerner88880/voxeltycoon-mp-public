using System;
using System.Collections.Generic;

namespace SimTest;

/// <summary>Очередь событий: по времени, а при равном времени — в порядке постановки.</summary>
internal sealed class EventLoop(VirtualClock clock, Trace trace)
{
    private readonly PriorityQueue<(long Id, string Name, Action Body), (long Due, long Id)> _queue = new();

    private readonly HashSet<long> _waiting = new();

    private long _nextId;

    private long _sameTime;

    /// <summary>Проверки, которые выполняются после каждого события.</summary>
    public Action AfterEvent;

    public long MaxEvents = 5_000_000;

    public long MaxSameTime = 20_000;

    /// <summary>Остановиться после события с этим порядковым номером; 0 — не останавливаться.</summary>
    public long StopAt;

    public long Done { get; private set; }

    public int Waiting => _waiting.Count;

    public long After(long delayMs, string name, Action body)
    {
        if (delayMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(delayMs), delayMs, "an event cannot be in the past");
        }
        long id = ++_nextId;
        _queue.Enqueue((id, name, body), (clock.NowMs + delayMs, id));
        _waiting.Add(id);
        return id;
    }

    public bool Cancel(long id) => _waiting.Remove(id);

    /// <summary>Выполнить всё до endMs включительно и перевести часы на endMs.</summary>
    public void RunUntil(long endMs)
    {
        while (_queue.TryPeek(out var next, out var at) && at.Due <= endMs)
        {
            _queue.Dequeue();
            if (!_waiting.Remove(next.Id))
            {
                continue;
            }
            _sameTime = at.Due == clock.NowMs ? _sameTime + 1 : 1;
            clock.MoveTo(at.Due);
            Done++;
            trace.Step(Done, clock.NowMs);
            if (Done > MaxEvents)
            {
                throw new SimFailure("LIMIT_EVENTS", next.Name, $"more than {MaxEvents} events");
            }
            if (_sameTime > MaxSameTime)
            {
                throw new SimFailure("LIMIT_SAME_TIME", next.Name, $"more than {MaxSameTime} events at {clock.NowMs} ms");
            }
            next.Body();
            AfterEvent?.Invoke();
            if (Done == StopAt)
            {
                throw new StopRequested();
            }
        }
        clock.MoveTo(Math.Max(endMs, clock.NowMs));
    }
}

/// <summary>Дошли до события из --stop-at.</summary>
internal sealed class StopRequested : Exception;

/// <summary>Провал проверки. Код и ключ объекта не меняются от запуска к запуску: по ним сокращается запись.</summary>
internal sealed class SimFailure(string code, string key, string details) : Exception($"{code} {key}: {details}")
{
    public string Code => code;

    public string Key => key;
}
