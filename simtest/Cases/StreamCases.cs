using System.Collections.Generic;
using System.Linq;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using Verdict = VoxelTycoonMP.OperationStreams.Verdict;

namespace SimTest;

/// <summary>Настоящий OperationStreams: повторы, отказы, отложенные и брошенные команды, смена мира и входа.</summary>
internal static class StreamCases
{
    private const int Peer = 11;

    private const string Nonce = "session-A";

    public static IEnumerable<SimCase> All()
    {
        yield return new SimCase("ops.duplicate-applied", DuplicateApplied);
        yield return new SimCase("ops.lost-ack", LostAck);
        yield return new SimCase("ops.pending", Pending);
        yield return new SimCase("ops.rejected", Rejected);
        yield return new SimCase("ops.deferred", Deferred);
        yield return new SimCase("ops.abandoned", Abandoned);
        yield return new SimCase("ops.open-gap", OpenGap);
        yield return new SimCase("ops.lifecycle", Lifecycle);
        yield return new SimCase("ops.identity", Identity, ModErrors: 2);
        yield return new SimCase("ops.reconnect", Reconnect);
    }

    internal static Input Company(long money) => new() { Event = "company", Company = 1, Amount = money };

    internal static Input Connect(string guest, int peer, long delayMs = 0) => new()
    {
        Event = "connect", Guest = guest, Company = 1, Peer = peer, Session = "session-" + guest, Owner = "owner-" + guest, DelayMs = delayMs
    };

    internal static Input Send(long atMs, string guest, long opSeq, string op, long amount, int cell = 0) => new()
    {
        AtMs = atMs, Event = "send", Guest = guest, OpSeq = opSeq, Op = op, Amount = amount, Cell = cell
    };

    private static void Register(CaseContext context)
    {
        NetSession.Connected.Add(Peer);
        context.Check(OperationStreams.RegisterPeer(Peer, Nonce, 0, "owner-A"), "register", "the host takes the guest");
    }

    private static Verdict Begin(CaseContext context, long opSeq, string content = null)
    {
        var verdict = OperationStreams.Begin(Peer, Nonce, opSeq, content ?? "h" + opSeq, out long worldSeq);
        context.Trace.Write("begin", ("opSeq", opSeq), ("verdict", verdict.ToString()), ("worldSeq", worldSeq));
        return verdict;
    }

    private static void Do(CaseContext context, long opSeq)
    {
        if (Begin(context, opSeq) != Verdict.Proceed)
        {
            context.Check(false, $"command {opSeq}", "must be new");
        }
        OperationStreams.Complete(Peer, Nonce, opSeq, true, out _);
    }

    private static void DuplicateApplied(CaseContext context)
    {
        Register(context);
        context.Same(Verdict.Proceed, Begin(context, 1), "first");
        OperationStreams.Complete(Peer, Nonce, 1, true, out long worldSeq);
        context.Same(1L, worldSeq, "world number");
        context.Same(Verdict.DuplicateApplied, OperationStreams.Begin(Peer, Nonce, 1, "h1", out long repeated), "repeat");
        context.Same(1L, repeated, "the repeat gets the same world number");
        context.Same(1L, OperationStreams.WorldSeq, "the world did not move");
    }

    // Ответ первому гостю потерян, второй гость тем временем делает своё; повтор не меняет мир второй раз
    private static void LostAck(CaseContext context)
    {
        var world = context.Play(
            Company(100),
            Connect("A", 11),
            Connect("B", 12),
            new Input { Event = "drop", Guest = "A", OpSeq = 1, Kind = "ack", Occurrence = 1 },
            Send(10, "A", 1, "spend", 30),
            Send(30, "B", 1, "spend", 20),
            new Input { AtMs = 100, Event = "repeat", Guest = "A", OpSeq = 1 },
            new Input { AtMs = 120, Event = "probe", Guest = "A", OpSeq = 1, Op = "spend", Amount = 31 });
        if (context.Minimized)
        {
            return;
        }
        context.SameList(new[] { "A 1 ok 1", "B 1 ok 2", "A 1 ok 1", "A 1 ContentMismatch 2" }, world.Answers, "answers of the host");
        context.Same(50L, world.Host.Get(MinimalWorld.Money(1)), "money");
        context.Same(2L, OperationStreams.WorldSeq, "world number");
        context.Same(1, world.Faults.Fired, "the answer was lost once");
    }

    private static void Pending(CaseContext context)
    {
        Register(context);
        context.Same(Verdict.Proceed, Begin(context, 1), "first");
        context.Same(Verdict.DuplicatePending, Begin(context, 1), "repeat while it runs");
        context.Same(1, OperationStreams.PendingCommandCount(), "one is open");
        OperationStreams.Complete(Peer, Nonce, 1, true, out _);
        context.Same(Verdict.DuplicateApplied, Begin(context, 1), "repeat after it");
    }

    private static void Rejected(CaseContext context)
    {
        Register(context);
        Begin(context, 1);
        OperationStreams.Complete(Peer, Nonce, 1, false, out _, 42);
        context.Same(Verdict.DuplicateRejected, Begin(context, 1), "repeat");
        context.Same(42, OperationStreams.ReasonOf(Peer, Nonce, 1), "reason");
        // записанный исход не переписать
        OperationStreams.Complete(Peer, Nonce, 1, true, out _);
        context.Same(Verdict.DuplicateRejected, Begin(context, 1), "the outcome is final");
        context.Same(0L, OperationStreams.WorldSeq, "the world did not move");
    }

    private static void Deferred(CaseContext context)
    {
        Register(context);
        Begin(context, 1);
        OperationStreams.Defer(Peer, Nonce, 1);
        context.Same(Verdict.DuplicatePending, Begin(context, 1), "repeat while deferred");
        context.Check(OperationStreams.IsDeferred(Peer, Nonce, 1), "deferred", "waits");
        context.Check(!OperationStreams.RetryDeferred(Peer, Nonce, 1, "other"), "other content", "is not run");
        context.Check(OperationStreams.RetryDeferred(Peer, Nonce, 1, "h1"), "same content", "is run");
        context.Check(!OperationStreams.RetryDeferred(Peer, Nonce, 1, "h1"), "second retry", "is not run");
        OperationStreams.Complete(Peer, Nonce, 1, true, out long worldSeq);
        context.Same(1L, worldSeq, "world number");

        Begin(context, 2);
        OperationStreams.Defer(Peer, Nonce, 2);
        OperationStreams.CompleteExpired(Peer, Nonce, 2);
        context.Check(!OperationStreams.RetryDeferred(Peer, Nonce, 2, "h2"), "expired", "is not run");
        context.Same(Verdict.DuplicateRejected, Begin(context, 2), "expired is refused");
        context.Same(1L, OperationStreams.WorldSeq, "the world did not move");
    }

    private static void Abandoned(CaseContext context)
    {
        Register(context);
        for (int i = 0; i < 4; i++)
        {
            context.Same(Verdict.Proceed, Begin(context, 1), $"try {i + 1}");
            OperationStreams.ForgetOp(Peer, Nonce, 1);
        }
        for (long opSeq = 2; opSeq <= 2500; opSeq++)
        {
            Do(context, opSeq);
        }
        context.Same(2499L, OperationStreams.WorldSeq, "world number");
        context.Same(Verdict.NoRecord, Begin(context, 1), "the abandoned one comes late");
        context.Same(Verdict.DuplicateApplied, Begin(context, 2490), "a recent one");
        context.Same(2499L, OperationStreams.WorldSeq, "the world did not move");
        context.Check(OperationStreams.ForgetPeer(Peer) < 1100, "history", "is cleaned");
    }

    private static void OpenGap(CaseContext context)
    {
        Register(context);
        for (long opSeq = 1; opSeq <= 4000; opSeq++)
        {
            if (opSeq is 1200 or 1300)
            {
                Begin(context, opSeq);
                continue;
            }
            Do(context, opSeq);
        }
        context.Same(Verdict.DuplicatePending, Begin(context, 1200), "the open one is not skipped");
        // гостя попросили обновиться: ту же команду он вправе прислать снова, и она ещё не выполнялась
        OperationStreams.ForgetOp(Peer, Nonce, 1300);
        context.Same(Verdict.Proceed, Begin(context, 1300), "the other open one can be asked again");
        OperationStreams.Complete(Peer, Nonce, 1300, true, out _);
        OperationStreams.Complete(Peer, Nonce, 1200, true, out _);
        Do(context, 4001);
        context.Same(Verdict.DuplicateApplied, Begin(context, 3990), "a recent one");
        context.Same(4001L, OperationStreams.WorldSeq, "world number");
        context.Check(OperationStreams.ForgetPeer(Peer) < 1100, "history", "is cleaned");
    }

    private static void Lifecycle(CaseContext context)
    {
        Register(context);
        Do(context, 1);
        Do(context, 2);
        int player = OperationStreams.PlayerIdOf(Peer);
        OperationStreams.ClearSessionPeersPreservingIdentity();
        context.Same(2L, OperationStreams.WorldSeq, "closing the party keeps the world number");
        context.Same(Verdict.NoStream, Begin(context, 3), "nobody is registered");
        Register(context);
        context.Check(OperationStreams.PlayerIdOf(Peer) > player, "player number", "is not given twice in one world");
        Do(context, 1);
        context.Same(3L, OperationStreams.WorldSeq, "and goes on");

        OperationStreams.OnWorldStarted();
        context.Same(0L, OperationStreams.WorldSeq, "a new world starts from zero");
        OperationStreams.SeedWorldSeq(70);
        OperationStreams.SeedWorldSeq(40);
        context.Same(70L, OperationStreams.WorldSeq, "the number from the save never goes back");
        Register(context);
        Do(context, 1);
        context.Same(71L, OperationStreams.WorldSeq, "and goes on from the save");
    }

    private static void Identity(CaseContext context)
    {
        Register(context);
        Do(context, 1);
        NetSession.Connected.Add(12);
        context.Check(!OperationStreams.RegisterPeer(12, Nonce, 0, "owner-B"), "foreign owner", "cannot take the stream");
        context.Check(!OperationStreams.RegisterPeer(12, Nonce, 0, "owner-A"), "live owner", "keeps the stream");
        context.Check(OperationStreams.RegisterPeer(12, "session-B", 0, "owner-B"), "second guest", "has an own stream");
        context.Same(Verdict.NoStream, OperationStreams.Begin(12, Nonce, 2, "h2", out _), "a foreign session is refused");
        context.Same(Verdict.NoStream, OperationStreams.Begin(12, null, 2, "h2", out _), "no session is refused");

        NetSession.Connected.Remove(Peer);
        NetSession.Connected.Add(13);
        context.Check(OperationStreams.RegisterPeer(13, Nonce, 0, "owner-A"), "return", "the owner takes the stream back");
        context.Same(Verdict.DuplicateApplied, OperationStreams.Begin(13, Nonce, 1, "h1", out _), "what was done stays done");
        context.Same(Verdict.NoStream, Begin(context, 2), "the old connection is refused");

        OperationStreams.RebindOwner(13, 77, "owner-A");
        NetSession.Connected.Remove(13);
        NetSession.Connected.Add(14);
        context.Check(OperationStreams.RegisterPeer(14, "session-A2", 77, "owner-A"), "new join", "the same owner starts anew");
        context.Same(Verdict.NoStream, OperationStreams.Begin(14, Nonce, 2, "h2", out _), "the former session is over");
        context.Same(Verdict.Proceed, OperationStreams.Begin(14, "session-A2", 1, "h1", out _), "numbers start again");
    }

    // Связь рвётся между выполнением и ответом: после возврата та же команда получает прежний ответ
    private static void Reconnect(CaseContext context)
    {
        var world = context.Play(
            Company(100),
            Connect("A", 11, 5),
            Connect("B", 12, 5),
            Send(10, "A", 1, "spend", 80),
            new Input { AtMs = 16, Event = "disconnect", Guest = "A" },
            Send(20, "B", 1, "cell", 7, 3),
            new Input { AtMs = 50, Event = "reconnect", Guest = "A", Peer = 21 },
            new Input { AtMs = 90, Event = "disconnect", Guest = "B" },
            Send(95, "A", 2, "cell", 8, 3),
            new Input { AtMs = 120, Event = "rejoin", Guest = "B", Peer = 22, Session = "session-B2" },
            Send(150, "B", 1, "cell", 9, 3));
        if (context.Minimized)
        {
            return;
        }
        context.SameList(new[] { "A 1 ok 1", "B 1 ok 2", "A 1 ok 1", "A 2 ok 3", "B 1 ok 4" }, world.Answers, "answers of the host");
        context.Same(20L, world.Host.Get(MinimalWorld.Money(1)), "money");
        context.Same(9L, world.Guests["A"].Values["cell:3"], "the other guest sees the last change");
    }
}
