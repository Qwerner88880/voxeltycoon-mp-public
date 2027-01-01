using System.Collections.Generic;

namespace SimTest;

internal interface IInputSource
{
    /// <summary>Когда следующее внешнее событие; null — больше не будет.</summary>
    long? NextAtMs { get; }

    Input Take(SimWorld world);
}

internal sealed class ScriptSource(IReadOnlyList<Input> script) : IInputSource
{
    private int _next;

    public long? NextAtMs => _next < script.Count ? script[_next].AtMs : null;

    public Input Take(SimWorld world) => script[_next++];
}

/// <summary>Случайные игроки: выбирают действие по тому, что у них происходит. Каждое выбранное действие записывается
/// целиком, поэтому повтор играет запись и генератор ему не нужен.</summary>
internal sealed class RandomPlayers(SimRandom random, int steps, int guests) : IInputSource
{
    private readonly Queue<Input> _ready = new();

    private readonly Dictionary<string, Input> _firstCommand = new();

    private readonly HashSet<string> _stalled = new();

    private long _at;

    private int _step = -1;

    private int _nextPeer = 100;

    private int _nextSession;

    public long? NextAtMs => _ready.Count > 0 || _step <= steps ? _at : null;

    public Input Take(SimWorld world)
    {
        if (_ready.Count == 0)
        {
            if (_step < 0)
            {
                Start();
            }
            else if (_step < steps)
            {
                Choose(world);
            }
            else
            {
                Finish(world);
            }
            _step++;
        }
        var input = _ready.Dequeue() with { AtMs = _at };
        if (_ready.Count == 0)
        {
            _at += 1 + random.Next(40);
        }
        return input;
    }

    private static string Name(int index) => ((char)('A' + index)).ToString();

    private void Add(Input input) => _ready.Enqueue(input);

    private void Start()
    {
        Add(new Input { Event = "settings", Amount = 300, DelayMs = 150 });
        Add(new Input { Event = "company", Company = 1, Amount = 2000 });
        Add(new Input { Event = "company", Company = 2, Amount = 2000 });
        for (int i = 0; i < guests; i++)
        {
            Add(new Input
            {
                Event = "connect", Guest = Name(i), Company = 1 + i % 2, Peer = ++_nextPeer, Session = NewSession(Name(i)),
                Owner = "owner-" + Name(i), DelayMs = 5 + 20 * i
            });
        }
    }

    private string NewSession(string guest) => $"session-{guest}-{++_nextSession}";

    private void Choose(SimWorld world)
    {
        string name = Name(random.Next(guests));
        var guest = world.Guests[name];
        if (!world.IsOnline(name))
        {
            _stalled.Remove(name);
            bool comesBack = random.Next(4) != 0;
            Add(comesBack
                ? new Input { Event = "reconnect", Guest = name, Peer = ++_nextPeer }
                : new Input { Event = "rejoin", Guest = name, Peer = ++_nextPeer, Session = NewSession(name) });
            if (!comesBack)
            {
                _firstCommand.Remove(name);
            }
            return;
        }
        int choice = random.Next(100);
        if (choice < 4)
        {
            bool stalled = _stalled.Add(name) || !_stalled.Remove(name);
            Add(new Input { Event = stalled ? "stall" : "resume", Guest = name });
            return;
        }
        if (choice < 7)
        {
            Add(new Input { Event = "disconnect", Guest = name });
            return;
        }
        if (choice < 11 && _firstCommand.TryGetValue(name, out var first) && !guest.Waiting.ContainsKey(first.OpSeq))
        {
            // очень поздний повтор первой команды, уже получившей ответ; через раз — с другим содержанием.
            // Без ответа нельзя: хост мог её не видеть и честно выполнил бы изменённую
            Add(first with { Event = "probe", Amount = first.Amount + random.Next(2) });
            return;
        }
        long opSeq = guest.LastOpSeq + 1;
        if (choice < 25)
        {
            Add(new Input { Event = "drop", Guest = name, OpSeq = opSeq, Kind = choice < 19 ? "ack" : "command", Occurrence = 1, Optional = true });
        }
        var command = Command() with { Event = "send", Guest = name, OpSeq = opSeq };
        if (command.Op is not "stale")
        {
            _firstCommand.TryAdd(name, command);
        }
        Add(command);
    }

    private Input Command()
    {
        int choice = random.Next(100);
        return choice switch
        {
            < 30 => new Input { Op = "spend", Amount = 50 * (1 + random.Next(12)) },
            < 45 => new Input { Op = "earn", Amount = 50 * (1 + random.Next(12)) },
            < 65 => new Input { Op = "cell", Cell = random.Next(64), Amount = random.Next(30) },
            < 74 => new Input { Op = "borrow", Amount = 1 + random.Next(4) },
            < 83 => new Input { Op = "repay", Amount = 1 + random.Next(4) },
            < 93 => new Input { Op = "spendLater", Amount = 50 * (1 + random.Next(12)) },
            _ => new Input { Op = "stale", Amount = 1 }
        };
    }

    // Все возвращаются и читают дальше: после этого копии обязаны сойтись
    private void Finish(SimWorld world)
    {
        for (int i = 0; i < guests; i++)
        {
            if (!world.IsOnline(Name(i)))
            {
                Add(new Input { Event = "reconnect", Guest = Name(i), Peer = ++_nextPeer });
            }
            else
            {
                Add(new Input { Event = "resume", Guest = Name(i) });
            }
        }
    }
}
