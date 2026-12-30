using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Проверки, которым не нужны файлы игры: их же собирает hosttest и запускает GitHub.
internal static partial class JoinFlowTests
{
    /// <summary>Только проверки этого файла; полный набор — Run().</summary>
    public static int RunWithoutGame()
    {
        _failed = 0;
        CheckMessage();
        CheckJoinWatch();
        return _failed;
    }

    private static int _failed;

    private static void Check(string name, bool ok, string detail = null)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name + (detail != null ? " :: " + detail : ""));
        if (!ok) _failed++;
    }

    private static string Source(string relative)
    {
        string dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "tools", "verify_all.cmd")))
        {
            dir = Directory.GetParent(dir)?.FullName;
        }
        return File.ReadAllText(Path.Combine(dir ?? ".", relative)).Replace("\r\n", "\n");
    }

    private static void CheckMessage()
    {
        Check("известие хоста идёт только гостю и мимо очереди входа",
            MessageClassification.DirectionOf(MsgType.JoinStatus) == MsgDirection.ToClient
            && MessageClassification.IsPumpFlow(MsgType.JoinStatus)
            && MessageClassification.BypassesReplay(MsgType.JoinStatus)
            && MessageClassification.LaneOf(MsgType.JoinStatus) == MsgLane.Control);
        Check("известие разбирает и меню, и открытый мир",
            Source("src/VoxelTycoonMP.Net/SaveSync/SaveSync.Pump.cs").Contains("or MsgType.JoinStatus")
            && Source("src/VoxelTycoonMP/ModEntry/ModEntry.Handlers.cs").Contains("[MsgType.JoinStatus] = AdmissionMessages.HandleCase_SaveTransfer"));
    }

    private static JoinWatch.Facts Waiting(double hostSilent, bool link = true, int signals = 0)
    {
        return new JoinWatch.Facts
        {
            State = SessionState.Connecting,
            LinkUp = link,
            HostSignalAge = hostSilent,
            HostSignals = signals
        };
    }

    private static JoinWatch.Facts Receiving(long bytes, double silent = 0.0, bool link = true)
    {
        return new JoinWatch.Facts
        {
            State = SessionState.ReceivingCheckpoint,
            LinkUp = link,
            HostSignalAge = double.PositiveInfinity,
            TransferSilence = silent,
            ReceivedBytes = bytes
        };
    }

    private static void CheckJoinWatch()
    {
        // хост готовит большой мир полторы минуты и всё это время подаёт известия
        var patient = new JoinWatch(0.0);
        bool gaveUp = false;
        for (double t = 0.0; t < 90.0; t += 0.5)
        {
            gaveUp |= patient.Next(Waiting(t % 3.0, signals: (int)(t / 3.0)), t) != JoinWatch.Step.Wait;
        }
        Check("хост готовит мир 90 с и сообщает об этом — гость ждёт", !gaveUp);
        Check("хост замолчал — вход заканчивается с объяснением",
            patient.Next(Waiting(JoinWatch.HostSilenceSeconds), 131.0) == JoinWatch.Step.HostSilent);
        Check("мир пошёл в загрузку — следить больше не за чем",
            patient.Next(new JoinWatch.Facts { State = SessionState.LoadingWorld }, 132.0) == JoinWatch.Step.Done);

        var broken = new JoinWatch(0.0);
        broken.Next(Receiving(0), 0.0);
        broken.Next(Receiving(8000000), 10.0);
        Check("обрыв посреди скачивания — сразу новая попытка",
            broken.Next(Receiving(8000000, link: false), 11.0) == JoinWatch.Step.Reconnect);
        Check("следующая — после паузы, а не каждый шаг",
            broken.Next(Waiting(1.0, link: false), 11.2) == JoinWatch.Step.Wait
            && broken.Next(Waiting(3.0, link: false), 13.5) == JoinWatch.Step.Reconnect);
        double now = 13.5;
        int attempts = 0;
        JoinWatch.Step step;
        while ((step = broken.Next(Waiting(now - 10.0, link: false), now)) != JoinWatch.Step.GiveUp && now < 1000.0)
        {
            attempts += step == JoinWatch.Step.Reconnect ? 1 : 0;
            now += 0.2;
        }
        Check("две минуты без движения — попытки кончаются", now is > 120.0 and < 140.0 && attempts is > 5 and < 20,
            $"{now:0} с, попыток {attempts}");

        // соединение Steam поднимается и к выключенному хосту: Hello уходит, ответа нет
        var dead = new JoinWatch(0.0);
        dead.Next(Receiving(8000000), 10.0);
        dead.Next(Waiting(0.0, link: false), 11.0);
        Check("после обрыва молчание хоста — повод для новой попытки",
            dead.Next(Waiting(JoinWatch.HostSilenceSeconds), 52.0) == JoinWatch.Step.Reconnect);
        Check("но не бесконечно: свой запрос движением вперёд не считается",
            dead.Next(Waiting(JoinWatch.HostSilenceSeconds), 131.0) == JoinWatch.Step.HostSilent);

        var stalled = new JoinWatch(0.0);
        stalled.Next(Receiving(1000), 1.0);
        Check("медленная передача не перезапускается", stalled.Next(Receiving(1000, 60.0), 61.0) == JoinWatch.Step.Wait);
        Check("вставшая — перезапускается", stalled.Next(Receiving(1000, 75.0), 76.0) == JoinWatch.Step.Reconnect);

        var assembling = new JoinWatch(0.0);
        var all = Receiving(5000, 80.0, link: false);
        all.AllReceived = true;
        Check("мир получен целиком: обрыв связи его распаковке не мешает", assembling.Next(all, 90.0) == JoinWatch.Step.Wait);

        var damaged = new JoinWatch(0.0);
        var failed = Receiving(5000);
        failed.TransferFailed = true;
        var steps = new List<JoinWatch.Step>();
        for (int i = 0; i < 3; i++)
        {
            steps.Add(damaged.Next(failed, i * 30.0));
        }
        Check("мир пришёл повреждённым — ещё две попытки, потом честный отказ",
            steps.SequenceEqual(new[] { JoinWatch.Step.Reconnect, JoinWatch.Step.Reconnect, JoinWatch.Step.GiveUp }));

        // наблюдатель за входом живёт в другом потоке и читает состояние раньше отметок передачи
        string offer = Source("src/VoxelTycoonMP.Net/SaveSync/SaveSync.Offer.cs");
        offer = offer.Substring(offer.IndexOf("private void HandleOffer(", StringComparison.Ordinal));
        int receiving = offer.IndexOf("SessionState.ReceivingCheckpoint, \"offer\"", StringComparison.Ordinal);
        int progress = offer.IndexOf("MultiplayerState.Progress = 0;", StringComparison.Ordinal);
        int silence = offer.IndexOf("MultiplayerState.LastProgressAt = ", StringComparison.Ordinal);
        Check("новое предложение мира не выглядит сорванной передачей",
            progress > 0 && progress < receiving && silence > 0 && silence < receiving);
        string menu = Source("src/VoxelTycoonMP.Patches/Windows/Menu/MainMenuFrame_AddMenuItems_Patch.cs");
        Check("вход из меню ведёт JoinWatch, а не счёт до 20 секунд",
            menu.Contains("WatchJoin(net, attemptId, generation, displayName, reasonTag);") && !menu.Contains("waitSeconds"));
    }
}
