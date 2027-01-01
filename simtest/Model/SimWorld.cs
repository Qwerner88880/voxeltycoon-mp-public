using System;
using System.Collections.Generic;
using System.Linq;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace SimTest;

/// <summary>Один хост с настоящим OperationStreams и его гости. Понимает внешние события Input; что с командой
/// делать — новая она, повтор или чужая, — решает мод, здесь только выполняют его ответ.</summary>
internal sealed class SimWorld
{
    private readonly VirtualClock _clock;

    private readonly EventLoop _loop;

    private readonly Trace _trace;

    private readonly HostStreamAdapter _streams;

    private readonly SimNetwork _network;

    private readonly SortedDictionary<string, GuestReplica> _guests = new(StringComparer.Ordinal);

    private long _retryMs;

    private long _deferMs = 200;

    private string _sabotage;

    public readonly MinimalWorld Host = new();

    public readonly FaultPlan Faults = new();

    public readonly Invariants Invariants = new();

    public readonly SortedDictionary<string, long> Counters = new(StringComparer.Ordinal);

    /// <summary>Ответы хоста по порядку: «гость номер исход мировой-номер».</summary>
    public readonly List<string> Answers = new();

    /// <summary>Что и в каком порядке дошло до хоста и что он ответил. По этому списку ту же партию проводит
    /// настоящий конвейер команд мода (patchtest --simulator). null — список не нужен.</summary>
    public List<string> HostScript;

    public SimWorld(VirtualClock clock, EventLoop loop, Trace trace)
    {
        (_clock, _loop, _trace) = (clock, loop, trace);
        _streams = new HostStreamAdapter(trace);
        _network = new SimNetwork(loop, clock, trace, Faults) { Deliver = Deliver };
        loop.AfterEvent = () => Invariants.AfterEvent(Host);
    }

    public IReadOnlyDictionary<string, GuestReplica> Guests => _guests;

    public bool IsOnline(string guest) => _network.IsUp(guest);

    public void Do(Input input)
    {
        _trace.Write("input", ("index", input.Index), ("do", input.Event), ("guest", input.Guest), ("opSeq", input.OpSeq));
        switch (input.Event)
        {
            case "settings":
                _retryMs = input.Amount;
                _deferMs = input.DelayMs == 0 ? _deferMs : input.DelayMs;
                break;
            case "company":
                Host.Set(MinimalWorld.Money(input.Company), input.Amount);
                Host.Set(MinimalWorld.Loans(input.Company), 0);
                Invariants.Start(input.Company, input.Amount);
                HostScript?.Add($"company {input.Company} {input.Amount}");
                break;
            case "connect":
                if (_guests.ContainsKey(input.Guest))
                {
                    throw Invalid(input, "already here");
                }
                _guests[input.Guest] = new GuestReplica(input.Guest, input.Company) { Owner = input.Owner, DelayMs = input.DelayMs };
                Join(input);
                break;
            case "reconnect":
            case "rejoin":
                if (IsOnline(Guest(input).Name))
                {
                    throw Invalid(input, "still online");
                }
                Join(input);
                break;
            case "disconnect":
                NetSession.Connected.Remove(Guest(input).Peer);
                HostScript?.Add($"leave {input.Guest} {Guest(input).Peer}");
                _network.Disconnect(input.Guest);
                break;
            case "stall":
            case "resume":
                _network.Stall(Guest(input).Name, input.Event == "stall");
                break;
            case "send":
                Issue(Guest(input), input);
                break;
            case "repeat":
                Repeat(Guest(input), input);
                break;
            case "probe":
                SendCommand(Guest(input), input.OpSeq, input.Command);
                break;
            case "drop":
                Faults.Drop(input.Kind, input.Guest, input.OpSeq, input.Occurrence, input.Optional);
                break;
            case "sabotage":
                _sabotage = input.Key;
                break;
            default:
                throw Invalid(input, "unknown event");
        }
    }

    /// <summary>Сбоев больше нет: каждая команда обязана получить ответ, а копии мира — совпасть, дважды подряд.</summary>
    public void Settle(long waitMs)
    {
        for (int round = 0; round < 2; round++)
        {
            _loop.RunUntil(_clock.NowMs + waitMs);
            foreach (var guest in _guests.Values)
            {
                if (guest.Waiting.Count > 0)
                {
                    throw new SimFailure("LOST_ANSWER", $"{guest.Name}:{guest.Waiting.Keys.First()}", $"{guest.Waiting.Count} command(s) never got an answer");
                }
                if (CanonicalState.FirstDifference(Host.Values, guest.Values) is { } difference)
                {
                    throw new SimFailure("DIVERGED", $"{guest.Name}:{difference.Key}", $"host {difference.Host}, guest {difference.Guest}, world {guest.WorldSeq}");
                }
            }
        }
        Faults.CheckAllFired();
        Invariants.AtTheEnd(OperationStreams.PendingCommandCount());
        foreach (var counter in Counters)
        {
            _trace.Write("total", ("name", counter.Key), ("count", counter.Value));
        }
    }

    private GuestReplica Guest(Input input)
    {
        return input.Guest != null && _guests.TryGetValue(input.Guest, out var guest) ? guest : throw Invalid(input, "no such guest");
    }

    private static SimFailure Invalid(Input input, string why) => new("INVALID_INPUT", input.Event, $"{input.Guest}: {why}");

    private void Count(string what) => Counters[what] = Counters.GetValueOrDefault(what) + 1;

    // «reconnect» — тот же поток команд, ожидания целы; «rejoin» — новый вход, прежние ожидания брошены
    private void Join(Input input)
    {
        var guest = _guests[input.Guest];
        NetSession.Connected.Add(input.Peer);
        string session = input.Session ?? guest.Session;
        if (session != guest.Session)
        {
            guest.Waiting.Clear();
            guest.LastOpSeq = 0;
        }
        guest.Peer = input.Peer;
        guest.Session = session;
        guest.HasWorld = false;
        guest.Connection = _network.Connect(guest.Name, guest.DelayMs);
        if (!_streams.Register(guest.Peer, session, guest.Owner))
        {
            throw new SimFailure("NOT_ADMITTED", guest.Name, session);
        }
        HostScript?.Add($"join {guest.Name} {guest.Peer} {session} {guest.Owner} {guest.Company}");
        Count(input.Event);
        Send(new SimFrame("baseline", false, guest.Name, guest.Connection, session, 0)
        {
            WorldSeq = OperationStreams.WorldSeq, Changes = Host.Values.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray()
        });
    }

    private void Send(SimFrame frame) => _network.Send(frame);

    private void Issue(GuestReplica guest, Input input)
    {
        if (input.OpSeq <= guest.LastOpSeq)
        {
            throw Invalid(input, $"number {input.OpSeq} after {guest.LastOpSeq}");
        }
        guest.LastOpSeq = input.OpSeq;
        guest.Waiting[input.OpSeq] = input.Command;
        Invariants.Asked(guest.Session, input.OpSeq, guest.Name, guest.Company, input.Command);
        SendCommand(guest, input.OpSeq, input.Command);
        ScheduleRepeat(guest, guest.Session, input.OpSeq);
    }

    private void Repeat(GuestReplica guest, Input input)
    {
        if (!guest.Waiting.TryGetValue(input.OpSeq, out var command))
        {
            throw Invalid(input, $"{input.OpSeq} does not wait");
        }
        SendCommand(guest, input.OpSeq, command);
    }

    private void ScheduleRepeat(GuestReplica guest, string session, long opSeq)
    {
        if (_retryMs == 0)
        {
            return;
        }
        _loop.After(_retryMs, "repeat", () =>
        {
            if (guest.Session != session || !guest.Waiting.TryGetValue(opSeq, out var command))
            {
                return;
            }
            if (guest.HasWorld && IsOnline(guest.Name))
            {
                Count("repeat");
                SendCommand(guest, opSeq, command);
            }
            ScheduleRepeat(guest, session, opSeq);
        });
    }

    private void SendCommand(GuestReplica guest, long opSeq, Command command)
    {
        Send(new SimFrame("command", true, guest.Name, guest.Connection, guest.Session, opSeq) { Command = command, Content = command.Text });
    }

    private void Deliver(SimFrame frame)
    {
        var guest = _guests[frame.Guest];
        switch (frame.Kind)
        {
            case "command":
                HostTakes(frame, guest);
                break;
            case "baseline":
                guest.TakeBaseline(frame);
                foreach (var waiting in guest.Waiting)
                {
                    SendCommand(guest, waiting.Key, waiting.Value);
                }
                break;
            case "change":
                guest.TakeChange(frame);
                break;
            case "ack":
                // «needsRefresh»: гость бросает команду, её номер остаётся дырой
                guest.Waiting.Remove(frame.OpSeq);
                break;
        }
    }

    private void HostTakes(SimFrame frame, GuestReplica guest)
    {
        HostScript?.Add($"command {guest.Name} {frame.OpSeq} {frame.Content}");
        var verdict = _streams.Begin(guest.Peer, frame.Session, frame.OpSeq, frame.Content, out long worldSeq);
        Count(verdict.ToString());
        switch (verdict)
        {
            case OperationStreams.Verdict.Proceed when frame.Command.Op == "stale":
                OperationStreams.ForgetOp(guest.Peer, frame.Session, frame.OpSeq);
                Answer(guest, frame.Session, frame.OpSeq, "needsRefresh", OperationStreams.WorldSeq, 0);
                break;
            case OperationStreams.Verdict.Proceed when frame.Command.Op == "spendLater":
                OperationStreams.Defer(guest.Peer, frame.Session, frame.OpSeq);
                int peer = guest.Peer;
                _loop.After(_deferMs, "deferred", () => RetryDeferred(frame, guest, peer));
                break;
            case OperationStreams.Verdict.Proceed:
                Execute(frame, guest);
                break;
            case OperationStreams.Verdict.DuplicatePending:
                break;
            case OperationStreams.Verdict.DuplicateApplied:
                Answer(guest, frame.Session, frame.OpSeq, "ok", worldSeq, 0);
                break;
            case OperationStreams.Verdict.DuplicateRejected:
                Answer(guest, frame.Session, frame.OpSeq, "rejected", OperationStreams.WorldSeq, OperationStreams.ReasonOf(guest.Peer, frame.Session, frame.OpSeq));
                break;
            default:
                Answer(guest, frame.Session, frame.OpSeq, verdict.ToString(), OperationStreams.WorldSeq, 0);
                break;
        }
    }

    // Как HostDeferredCommands.Retry: ждущая команда идёт за гостем, если он переподключился; ушёл совсем — отказ
    private void RetryDeferred(SimFrame frame, GuestReplica guest, int peer)
    {
        HostScript?.Add($"retry {guest.Name} {peer} {frame.Session} {frame.OpSeq} {frame.Content}");
        peer = OperationStreams.PeerOf(frame.Session, peer);
        if (!NetSession.Connected.Contains(peer))
        {
            _trace.Write("retryDeferred", ("session", frame.Session), ("opSeq", frame.OpSeq), ("again", "peer is gone"));
            _streams.Complete(peer, frame.Session, frame.OpSeq, false, 0);
            return;
        }
        bool again = OperationStreams.RetryDeferred(guest.Peer, frame.Session, frame.OpSeq, OperationStreams.HashOf(frame.Content));
        _trace.Write("retryDeferred", ("session", frame.Session), ("opSeq", frame.OpSeq), ("again", again));
        // потока уже нет: игрок вошёл заново, и его прежняя отложенная команда не выполняется
        if (again)
        {
            Execute(frame, guest);
        }
    }

    private void Execute(SimFrame frame, GuestReplica guest)
    {
        var changes = new List<KeyValuePair<string, long>>();
        int reason = Host.Apply(guest.Company, frame.Command, changes);
        bool applied = reason == 0;
        if (applied)
        {
            Invariants.Done(frame.Session, frame.OpSeq);
        }
        Count($"{frame.Command.Op}.{(applied ? "applied" : "rejected")}");
        long worldSeq = _streams.Complete(guest.Peer, frame.Session, frame.OpSeq, applied, reason);
        Sabotage(frame, applied);
        Answer(guest, frame.Session, frame.OpSeq, applied ? "ok" : "rejected", worldSeq, reason);
        if (!applied)
        {
            return;
        }
        foreach (var other in _guests.Values.Where(other => IsOnline(other.Name)))
        {
            Send(new SimFrame("change", false, other.Name, other.Connection, other.Session, frame.OpSeq) { WorldSeq = worldSeq, Changes = changes });
        }
    }

    private void Answer(GuestReplica guest, string session, long opSeq, string result, long worldSeq, int reason)
    {
        Answers.Add($"{guest.Name} {opSeq} {result} {worldSeq}");
        HostScript?.Add($"= {guest.Name} {opSeq} {result} {worldSeq}");
        Invariants.Answered(session, opSeq, result, worldSeq);
        Send(new SimFrame("ack", false, guest.Name, guest.Connection, session, opSeq) { Result = result, WorldSeq = worldSeq, Reason = reason });
    }

    // Намеренная порча — только чтобы убедиться, что проверки её видят (Checks/NegativeControls)
    private void Sabotage(SimFrame frame, bool applied)
    {
        if (_sabotage == null || !applied)
        {
            return;
        }
        switch (_sabotage)
        {
            case "doubleEffect":
                Invariants.Done(frame.Session, frame.OpSeq);
                break;
            case "wrongBalance":
                string money = MinimalWorld.Money(_guests[frame.Guest].Company);
                Host.Set(money, Host.Get(money) + 1);
                break;
            case "hiddenCell":
                _guests.Values.Last().Values["cell:-1"] = 1;
                break;
            default:
                throw new SimFailure("INVALID_INPUT", "sabotage", _sabotage);
        }
        _sabotage = null;
    }
}
