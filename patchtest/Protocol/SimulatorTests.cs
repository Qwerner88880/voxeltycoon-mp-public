using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using SimTest;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Записи симулятора (simtest/Fixtures/*.host.txt): всё, что дошло до хоста, по порядку проводит настоящий конвейер
// команд мода. Каждый ответ и мир в конце обязаны быть теми же, что в симуляторе. Общая только маленькая модель мира.
internal static class SimulatorTests
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    private static readonly ConcurrentQueue<Outgoing> Sent = new();
    private static int _failed;

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- Recordings of the simulator through the real command pipeline --");
        string[] scripts = Directory.GetFiles(Path.Combine(RepositoryRoot(), "simtest", "Fixtures"), "*.host.txt");
        Check($"there are recordings ({scripts.Length})", scripts.Length > 1);
        foreach (string script in scripts)
        {
            string name = Path.GetFileName(script);
            try
            {
                string[] lines = File.ReadAllLines(script);
                int[] peers = lines.Where(line => line.StartsWith("join ")).Select(line => int.Parse(line.Split(' ')[2])).Distinct().ToArray();
                using var bench = new HostBench(Sent, peers);
                Play(name, lines, bench);
            }
            catch (Exception ex)
            {
                Check($"{name}: {ex}", false);
            }
        }
        JoinAnew("over a new connection", 11, 13);
        JoinAnew("over the same connection", 11, 11);
        AbandonedOnTheGuest();
        return _failed == 0 ? 0 : 1;
    }

    private static void Check(string name, bool ok)
    {
        if (!ok) _failed++;
        Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  SIMTEST {name}");
    }

    private sealed class Guest
    {
        public int Peer, Company;
        public string Session;
    }

    private static void Play(string name, string[] lines, HostBench bench)
    {
        OperationStreams.OnWorldStarted();
        HostPeerRegistry.Clear();
        var world = new MinimalWorld();
        var guests = new Dictionary<string, Guest>();
        float now = 1000f;
        int answers = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            string[] part = lines[i].Split(' ');
            string expected = i + 1 < lines.Length && lines[i + 1].StartsWith("= ") ? lines[i + 1] : null;
            switch (part[0])
            {
                case "company":
                    world.Set(MinimalWorld.Money(int.Parse(part[1])), long.Parse(part[2]));
                    world.Set(MinimalWorld.Loans(int.Parse(part[1])), 0);
                    continue;
                case "join":
                    guests[part[1]] = new Guest { Peer = int.Parse(part[2]), Session = part[3], Company = int.Parse(part[5]) };
                    Join(part[1], guests[part[1]], part[4]);
                    continue;
                case "leave":
                    HostPeerRegistry.Remove(int.Parse(part[2]));
                    NetSession.PeerSenders.TryRemove(int.Parse(part[2]), out _);
                    continue;
                case "command":
                    Command(bench, world, guests[part[1]], long.Parse(part[2]), part[3]);
                    break;
                case "retry":
                    Retry(bench, world, guests[part[1]].Company, int.Parse(part[2]), part[3], long.Parse(part[4]), part[5], now += 10f);
                    break;
                case "=":
                    continue;
                default:
                    goto values;
            }
            string got = Answer(guests, expected != null);
            answers += got == null ? 0 : 1;
            if (!SameAnswer(expected, got))
            {
                Check($"{name}: line {i + 1} «{lines[i]}» is answered «{got ?? "nothing"}», the simulator says «{expected ?? "nothing"}»", false);
                return;
            }
        }
        values:
        string[] end = world.Values.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}").ToArray();
        string[] wanted = lines.Skip(lines.Length - end.Length).ToArray();
        Check($"{name}: {answers} answers are the same", answers == lines.Count(line => line.StartsWith("= ")));
        Check($"{name}: the world is the same ({end.Length} values, number {OperationStreams.WorldSeq})", end.SequenceEqual(wanted));
        Check($"{name}: nothing is left open", OperationStreams.PendingCommandCount() == 0 && !MutationJournal.Usable && !MpTaint.Active);
    }

    // Настоящий гость после обрыва входит с новым JoinNonce (ReconnectDriver), а допускает его AdmitHostPeer:
    // ждавшая команда отменяется и не выполняется, её номер в новом входе свободен
    private static void JoinAnew(string how, int before, int after)
    {
        using var bench = new HostBench(Sent, before, after);
        OperationStreams.OnWorldStarted();
        HostPeerRegistry.Clear();
        PlayerRegistry.Clear();
        while (Sent.TryDequeue(out _)) { }
        var world = new MinimalWorld();
        world.Set(MinimalWorld.Money(1), 1000);
        string owner = Guid.NewGuid().ToString("N");
        var guest = new Guest { Peer = before, Session = "first", Company = 1 };
        Admit(guest, owner);
        Command(bench, world, guest, 1, "spendLater:300:0");
        HostDeferredCommands.Queue.Add(new DeferredCommand
        {
            Json = "spendLater:300:0", Msg = Message("first", 1, "spendLater:300:0"), PeerKey = before, Hash = OperationStreams.HashOf("spendLater:300:0"), QueuedAt = 1000f, Bytes = 1
        });
        bool waited = OperationStreams.PendingCommandCount() == 1;
        if (after != before) NetSession.PeerSenders.TryRemove(before, out _);
        guest.Peer = after;
        guest.Session = "second";
        Admit(guest, owner);
        Check($"joining anew {how} cancels the waiting command", waited && HostDeferredCommands.Queue.Count == 0 && OperationStreams.PendingCommandCount() == 0);
        bench.Instance.RetryDeferredCommands(1010f, _ => world.Set(MinimalWorld.Money(1), 0));
        Command(bench, world, guest, 1, "spend:100:0");
        string answer = Answer(new() { ["A"] = guest }, true);
        Check($"joining anew {how}: number 1 is free again, only it is answered and paid ({answer})",
            SameAnswer("= A 1 ok 1", answer) && Answer(new() { ["A"] = guest }, false) == null && world.Get(MinimalWorld.Money(1)) == 900);
    }

    private static void Admit(Guest guest, string owner)
    {
        var hello = new NetMessage { Type = MsgType.Hello, JoinNonce = guest.Session, PlayerIdentityGuid = owner, PlayerName = "A" };
        if (!AdmissionMessages.AdmitHostPeer(guest.Peer, hello)) throw new InvalidOperationException("not admitted");
        HostPeerRegistry.Remove(guest.Peer);
        HostPeerRegistry.Open(guest.Peer, "A", guest.Session);
        HostPeerRegistry.SetPhase(guest.Peer, HostPeerPhase.Ready);
        HostPeerRegistry.MarkReady(guest.Peer, out _);
    }

    private static void AbandonedOnTheGuest()
    {
        PendingCommands.Reset();
        MultiplayerState.UnansweredBeforeRejoin = 0;
        object journal = typeof(PendingCommands).GetProperty("Pending", Any).GetValue(null);
        var pending = (Dictionary<long, PendingCommands.Entry>)journal;
        foreach (PendingCommands.State state in Enum.GetValues<PendingCommands.State>())
        {
            pending[(long)state + 1] = new PendingCommands.Entry { OpSeq = (long)state + 1, State = state };
        }
        PendingCommands.Abandon();
        PendingCommands.Abandon();
        Check("joining anew counts the actions without an answer once", MultiplayerState.UnansweredBeforeRejoin == 2 && pending.Count == 0);
        MultiplayerState.UnansweredBeforeRejoin = 0;
        string driver = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "VoxelTycoonMP", "Core", "Session", "ReconnectDriver.cs"));
        int abandon = driver.IndexOf("PendingCommands.Abandon();", StringComparison.Ordinal);
        Check("the guest gives them up before taking a new number", abandon > 0 && abandon < driver.IndexOf("MultiplayerState.RegenerateClientJoinNonce();", StringComparison.Ordinal));
    }

    private static void Join(string name, Guest guest, string owner)
    {
        HostPeerRegistry.Open(guest.Peer, name, guest.Session);
        HostPeerRegistry.SetPhase(guest.Peer, HostPeerPhase.Ready);
        HostPeerRegistry.MarkReady(guest.Peer, out _);
        if (!OperationStreams.RegisterPeer(guest.Peer, guest.Session, 0, owner)) throw new InvalidOperationException($"{name} is not admitted");
    }

    private static NetMessage Message(string session, long opSeq, string content)
    {
        var message = new NetMessage { Type = MsgType.BuildIntent, JoinNonce = session, OpSeq = opSeq };
        if (content.StartsWith("stale:"))
        {
            // гость видел другую версию участка: настоящий путь отвечает «обнови и повтори»
            string zone = ObjectVersions.ZoneKey(0, 0);
            ObjectVersions.Bump(zone, "someone else");
            message.ExpectedKeys = new[] { zone };
            message.ExpectedVersions = new[] { (long)ObjectVersions.Get(zone) + 100 };
        }
        return message;
    }

    private static void Command(HostBench bench, MinimalWorld world, Guest guest, long opSeq, string content)
    {
        var message = Message(guest.Session, opSeq, content);
        if (!(bool)Host("BeginHostOperation", message, guest.Peer, content)) return;
        if (content.StartsWith("spendLater:"))
        {
            // DeferHostOperation ставит в очередь по часам Unity, которых здесь нет; остальное — как в нём
            NetSession.EndOpBuffer(flush: false, 0);
            MpOpContext.EndOp();
            MutationJournal.Close();
            OperationStreams.Defer(guest.Peer, guest.Session, opSeq);
            return;
        }
        Execute(world, guest.Company, content);
        Host("CompleteHostOperation", message, guest.Peer, content, true);
    }

    private static void Retry(HostBench bench, MinimalWorld world, int company, int peer, string session, long opSeq, string content, float now)
    {
        HostDeferredCommands.Queue.Clear();
        HostDeferredCommands.Queue.Add(new DeferredCommand
        {
            Json = content, Msg = Message(session, opSeq, content), PeerKey = peer, Hash = OperationStreams.HashOf(content), QueuedAt = now, Bytes = 1
        });
        typeof(ModEntry).GetMethod("EnsureMsgHandlers", Any).Invoke(bench.Instance, null);
        var handlers = (Dictionary<MsgType, Action<NetMessage, int>>)typeof(ModEntry).GetField("_msgHandlers", Any).GetValue(bench.Instance);
        var original = handlers[MsgType.BuildIntent];
        handlers[MsgType.BuildIntent] = (_, _) => Execute(world, company, content);
        try
        {
            bench.Instance.RetryDeferredCommands(now, HostDeferredCommands.RetryCore);
        }
        finally
        {
            handlers[MsgType.BuildIntent] = original;
        }
    }

    private static void Execute(MinimalWorld world, int company, string content)
    {
        string[] part = content.Split(':');
        int refusal = world.Apply(company, new Command(part[0], long.Parse(part[1]), int.Parse(part[2])), new List<KeyValuePair<string, long>>());
        if (refusal != 0) MpOpContext.Reject(refusal == MinimalWorld.NoMoney ? "not_enough_money" : "loan_limit_reached");
    }

    private static object Host(string method, params object[] arguments) => typeof(ModEntry).GetMethod(method, Any).Invoke(null, arguments);

    // ответ уходит через очередь отправки; если по записи его быть не должно, ждём ровно столько, чтобы лишний успел прийти
    // Чей ответ — решает подключение, в которое он ушёл, и вход, которым он подписан: запись о получателе не подсказывает
    private static string Answer(Dictionary<string, Guest> guests, bool wait)
    {
        var deadline = DateTime.UtcNow.AddSeconds(wait ? 2 : 0.03);
        while (DateTime.UtcNow < deadline)
        {
            while (Sent.TryDequeue(out var sent))
            {
                if (sent.Message is not { Type: MsgType.OperationResult } message) continue;
                string guest = guests.Where(pair => pair.Value.Peer == sent.Peer).Select(pair => pair.Key).SingleOrDefault() ?? $"peer:{sent.Peer}";
                string session = guests.TryGetValue(guest, out var known) && known.Session == message.JoinNonce ? "" : $" session:{message.JoinNonce}";
                return $"= {guest} {message.OpSeq} {message.ResultCode} {message.WorldSeq}{session}";
            }
            Thread.Sleep(1);
        }
        return null;
    }

    private static bool SameAnswer(string expected, string got)
    {
        if (expected == null || got == null) return expected == got;
        string[] part = expected.Split(' ');
        int code = part[3] switch
        {
            "ok" => NetSession.OpResultCodes.Ok,
            "rejected" => NetSession.OpResultCodes.Rejected,
            "needsRefresh" => NetSession.OpResultCodes.NeedsRefresh,
            var verdict => CommandPipeline.AckCodeOf(Enum.Parse<OperationStreams.Verdict>(verdict))
        };
        return got == $"= {part[1]} {part[2]} {code} {part[4]}";
    }

    private static string RepositoryRoot()
    {
        string directory = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(directory, "version.json"))) directory = Path.GetDirectoryName(directory);
        return directory;
    }
}
