using System;
using System.Collections.Generic;
using System.Linq;

namespace SimTest;

/// <summary>Надёжная связь: в одну сторону сообщения не обгоняют друг друга. Бывает задержка, остановка чтения
/// и обрыв; сообщения прежнего подключения новому не достаются. Потери задаёт только FaultPlan.</summary>
internal sealed class SimNetwork(EventLoop loop, VirtualClock clock, Trace trace, FaultPlan faults)
{
    private sealed class Link
    {
        public int Connection;

        public bool Up;

        public long DelayMs;

        public bool Stalled;

        public readonly long[] LastDueMs = new long[2];

        public readonly Queue<SimFrame> Unread = new();
    }

    private readonly Dictionary<string, Link> _links = new();

    private long _attempts;

    public Action<SimFrame> Deliver;

    public int Connect(string guest, long delayMs)
    {
        if (!_links.TryGetValue(guest, out var link))
        {
            _links[guest] = link = new Link();
        }
        link.Connection++;
        link.Up = true;
        link.DelayMs = delayMs;
        link.Stalled = false;
        link.Unread.Clear();
        Array.Clear(link.LastDueMs);
        return link.Connection;
    }

    public void Disconnect(string guest) => _links[guest].Up = false;

    public bool IsUp(string guest) => _links.TryGetValue(guest, out var link) && link.Up;

    public void Send(SimFrame frame)
    {
        frame = frame with { Attempt = ++_attempts, Bytes = frame.Bytes?.ToArray() };
        var link = _links[frame.Guest];
        if (!link.Up || link.Connection != frame.Connection)
        {
            trace.Write("lost", ("kind", frame.Kind), ("guest", frame.Guest), ("opSeq", frame.OpSeq), ("attempt", frame.Attempt), ("why", "offline"));
            return;
        }
        int way = frame.ToHost ? 1 : 0;
        long due = Math.Max(clock.NowMs + link.DelayMs, link.LastDueMs[way]);
        link.LastDueMs[way] = due;
        loop.After(due - clock.NowMs, frame.Kind, () => Arrive(link, frame));
    }

    /// <summary>Гость перестал или снова начал читать; накопленное он прочтёт по порядку.</summary>
    public void Stall(string guest, bool stalled)
    {
        var link = _links[guest];
        link.Stalled = stalled;
        while (!link.Stalled && link.Unread.TryDequeue(out var frame))
        {
            Receive(link, frame);
        }
    }

    private void Arrive(Link link, SimFrame frame)
    {
        if (link.Stalled && !frame.ToHost)
        {
            link.Unread.Enqueue(frame);
            return;
        }
        Receive(link, frame);
    }

    private void Receive(Link link, SimFrame frame)
    {
        string why = !link.Up || link.Connection != frame.Connection ? "old connection" : faults.Takes(frame) ? "fault" : null;
        if (why != null)
        {
            trace.Write("lost", ("kind", frame.Kind), ("guest", frame.Guest), ("opSeq", frame.OpSeq), ("attempt", frame.Attempt), ("why", why));
            return;
        }
        trace.Write("receive", ("kind", frame.Kind), ("by", frame.ToHost ? "host" : frame.Guest), ("from", frame.ToHost ? frame.Guest : "host"),
            ("opSeq", frame.OpSeq), ("attempt", frame.Attempt), ("worldSeq", frame.WorldSeq), ("result", frame.Result));
        Deliver(frame);
    }
}
