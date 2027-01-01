using System;
using System.Collections.Generic;
using System.Linq;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using Step = VoxelTycoonMP.JoinWatch.Step;

namespace SimTest;

/// <summary>Настоящие JoinWatch (терпение входа) и ResendQueue (повторная рассылка по частям).</summary>
internal static class SessionCases
{
    public static IEnumerable<SimCase> All()
    {
        yield return new SimCase("join.boundaries", Boundaries);
        yield return new SimCase("join.progress", Progress);
        yield return new SimCase("resend.isolation", Isolation);
        yield return new SimCase("resend.cap", Cap);
        yield return new SimCase("resend.swallowed", Swallowed);
    }

    private static JoinWatch.Facts Connecting(double hostSilent, bool linkUp = true) => new()
    {
        State = SessionState.Connecting, LinkUp = linkUp, HostSignalAge = hostSilent
    };

    private static JoinWatch.Facts Receiving(double silent, bool linkUp = true, long bytes = 0, int signals = 0, bool all = false, bool failed = false) => new()
    {
        State = SessionState.ReceivingCheckpoint, LinkUp = linkUp, TransferSilence = silent, ReceivedBytes = bytes, HostSignals = signals,
        AllReceived = all, TransferFailed = failed
    };

    private static void Boundaries(CaseContext context)
    {
        void One(string name, JoinWatch.Facts facts, double now, Step expected) => context.Same(expected, new JoinWatch(0).Next(facts, now), name);

        One("host silent 39.999", Connecting(39.999), 40, Step.Wait);
        One("host silent 40", Connecting(40), 40, Step.HostSilent);
        One("host silent 40.001", Connecting(40.001), 41, Step.HostSilent);
        One("transfer silent 74.999", Receiving(74.999), 75, Step.Wait);
        One("transfer silent 75", Receiving(75), 75, Step.Reconnect);
        One("no link 119.999", Receiving(0, linkUp: false), 119.999, Step.Reconnect);
        One("no link 120", Receiving(0, linkUp: false), 120, Step.GiveUp);
        One("no link while connecting 120", Connecting(0, linkUp: false), 120, Step.GiveUp);
        One("all received, no link", Receiving(500, linkUp: false, all: true), 500, Step.Wait);
        foreach (var state in Enum.GetValues<SessionState>().Where(state => state is not (SessionState.Connecting or SessionState.ReceivingCheckpoint)))
        {
            One($"{state}", new JoinWatch.Facts { State = state }, 500, Step.Done);
        }
        // после обрыва молчание хоста — ещё одна попытка, а не приговор
        var watch = new JoinWatch(0);
        context.Same(Step.Reconnect, watch.Next(Connecting(0, linkUp: false), 1), "broken link");
        context.Same(Step.Reconnect, watch.Next(Connecting(41), 42), "silence after a broken link");
        context.Same(Step.HostSilent, watch.Next(Connecting(200), 200), "silence after all patience");
    }

    // Часы идут по миллисекунде через границы, шаги видны глазами гостя
    private static void Progress(CaseContext context)
    {
        double now() => context.Clock.Seconds;
        var watch = new JoinWatch(now());
        context.Loop.RunUntil(100_000);
        context.Same(Step.Wait, watch.Next(Receiving(0, bytes: 10), now()), "first bytes at 100 s");
        context.Loop.RunUntil(219_999);
        context.Same(Step.Reconnect, watch.Next(Receiving(0, linkUp: false, bytes: 10), now()), "119.999 s after them");
        context.Loop.RunUntil(220_000);
        context.Same(Step.GiveUp, watch.Next(Receiving(0, linkUp: false, bytes: 10), now()), "120 s after them");
        context.Same(Step.Reconnect, watch.Next(Receiving(0, linkUp: false, bytes: 11), now()), "one more byte");
        context.Same(1, watch.Attempts, "attempts are counted anew");
        context.Same(Step.Wait, watch.Next(Receiving(0, linkUp: false, bytes: 11), now()), "pause between attempts");
        context.Loop.RunUntil(222_000);
        context.Same(Step.Reconnect, watch.Next(Receiving(0, linkUp: false, bytes: 11), now()), "two seconds later");
        context.Loop.RunUntil(339_000);
        context.Same(Step.Reconnect, watch.Next(Receiving(0, linkUp: false, bytes: 11, signals: 1), now()), "news from the host");
        context.Loop.RunUntil(341_500);
        context.Same(Step.Reconnect, watch.Next(Receiving(0, linkUp: false, bytes: 11, signals: 1), now()), "give-up time moved");
        context.Same(Step.Done, watch.Next(new JoinWatch.Facts { State = SessionState.LoadingWorld }, now()), "the world is loading");

        watch = new JoinWatch(now());
        var steps = Enumerable.Range(0, 3).Select(_ => watch.Next(Receiving(0, failed: true), now()).ToString());
        context.SameList(new[] { "Reconnect", "Reconnect", "GiveUp" }, steps, "three broken transfers");
    }

    /// <summary>Гостям раздают части состояния; отказ части задаёт случай. Возвращает моменты попыток.</summary>
    private sealed class Resending(CaseContext context)
    {
        public readonly ResendQueue Queue = new();

        public readonly List<string> Sent = new();

        public readonly List<string> Failed = new();

        public void Add(string guest, string part, Func<bool> delivers)
        {
            Queue.Add($"{guest}.{part}", () =>
            {
                if (!delivers())
                {
                    throw new InvalidOperationException("lost");
                }
                Sent.Add($"{guest}.{part}@{context.Clock.NowMs / 1000}");
            });
        }

        // как мод: раз в секунду, Ready всегда раньше Run
        public void TickUntil(long seconds)
        {
            for (long at = context.Clock.NowMs / 1000; at <= seconds; at++)
            {
                context.Loop.RunUntil(at * 1000);
                if (Queue.Count > 0 && Queue.Ready(context.Clock.SecondsF))
                {
                    Queue.Run(context.Clock.SecondsF, (name, _) => Failed.Add($"{name}@{context.Clock.NowMs / 1000}"));
                }
            }
        }
    }

    private static void Isolation(CaseContext context)
    {
        var resending = new Resending(context);
        int left = 2;
        resending.Add("A", "roads", () => left-- <= 0);
        resending.Add("B", "roads", () => true);
        resending.Add("A", "money", () => true);
        resending.TickUntil(100);
        context.SameList(new[] { "A.roads@0", "A.roads@20" }, resending.Failed, "failures");
        context.SameList(new[] { "B.roads@0", "A.money@0", "A.roads@60" }, resending.Sent, "each part once");
        context.Same(0, resending.Queue.Count, "nothing waits");
    }

    private static void Cap(CaseContext context)
    {
        var resending = new Resending(context);
        bool works = false;
        resending.Add("A", "roads", () => works);
        resending.TickUntil(640);
        works = true;
        resending.TickUntil(800);
        context.SameList(new[] { "0", "20", "60", "140", "300", "460", "620" }, resending.Failed.Select(at => at.Split('@')[1]), "pauses stop at 160 s");
        context.SameList(new[] { "A.roads@780" }, resending.Sent, "delivered");
        works = false;
        resending.Add("A", "money", () => works);
        resending.TickUntil(825);
        context.SameList(new[] { "A.money@800", "A.money@820" }, resending.Failed.Skip(7), "a new trouble starts from the short pause");
    }

    // Предел очереди: отправка «прошла», а гость ничего не получил. Увидеть это может только сверка данных
    private static void Swallowed(CaseContext context)
    {
        var host = new Dictionary<string, long> { ["A.roads"] = 5 };
        var guest = new Dictionary<string, long>();
        var queue = new ResendQueue();
        queue.Add("A.roads", () => { });
        context.Same(0, queue.Run(0, (_, _) => { }), "the queue sees no failure");
        context.Same(0, queue.Count, "and is empty");
        context.Same("A.roads", CanonicalState.FirstDifference(host, guest)?.Key, "but the guest has nothing");
    }
}
