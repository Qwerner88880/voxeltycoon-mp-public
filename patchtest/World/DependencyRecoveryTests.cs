using System;
using System.Collections.Generic;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Этап 2: журнал удалений хоста + планировщик запросов клиента.
// Всё на фейковых часах; ни одного Sleep.
internal static class DependencyRecoveryTests
{
    private static int _failed;

    private sealed class FakeClock
    {
        public float Now;
        public float Tick() => Now;
    }

    private static void Check(string name, bool ok)
    {
        if (ok)
        {
            Console.WriteLine("  PASS  " + name);
        }
        else
        {
            _failed++;
            Console.WriteLine("  FAIL  " + name);
        }
    }

    private sealed class SchedulerHarness
    {
        public FakeClock Clock = new FakeClock { Now = 1000f };
        public int NextId;
        public readonly List<string> Resyncs = new List<string>();
        public readonly List<(string key, byte status, long worldSeq)> Terminals = new List<(string, byte, long)>();
        public DependencyQueryScheduler Scheduler;

        public SchedulerHarness()
        {
            Scheduler = new DependencyQueryScheduler(Clock.Tick, () => ++NextId,
                key => Resyncs.Add(key),
                (key, status, worldSeq) => Terminals.Add((key, status, worldSeq)));
        }
    }

    public static int Run()
    {
        _failed = 0;

        // ===== ЖУРНАЛ УДАЛЕНИЙ (хост) =====

        // Ж1: запись видна сразу, worldSeq возвращается как доказательство
        var journal1 = new DependencyRemovalJournal(ttlSeconds: 60f);
        journal1.Record(new[] { "7|1,2,3", "8|4,5,6" }, worldSeq: 42L, now: 100f);
        Check("Ж1 свежая запись даёт Removed с worldSeq",
            journal1.TryGetRecent("7|1,2,3", 120f, out long seq1) && seq1 == 42L);

        // Ж2: TTL — по истечении 60с запись перестаёт быть доказательством
        Check("Ж2 запись старше TTL не доказывает снос",
            !journal1.TryGetRecent("7|1,2,3", 161f, out _));
        Check("Ж2 неизвестный ключ — не доказательство",
            !journal1.TryGetRecent("9|0,0,0", 120f, out _));

        // Ж3: граница TTL: ровно 60с — ещё доказывает
        var journal3 = new DependencyRemovalJournal(60f);
        journal3.Record(new[] { "1|0,0,1" }, 5L, 10f);
        Check("Ж3 ровно TTL (60с) — ещё доказывает", journal3.TryGetRecent("1|0,0,1", 70f, out long seq3) && seq3 == 5L);
        Check("Ж3 TTL+0.1 — уже нет", !journal3.TryGetRecent("1|0,0,1", 70.1f, out _));

        // Ж4: перезапись той же позиции более поздним сносом обновляет worldSeq
        var journal4 = new DependencyRemovalJournal(60f);
        journal4.Record(new[] { "3|0,0,3" }, 1L, 10f);
        journal4.Record(new[] { "3|0,0,3" }, 9L, 50f);
        Check("Ж4 повторный снос обновляет worldSeq",
            journal4.TryGetRecent("3|0,0,3", 60f, out long seq4) && seq4 == 9L);

        // Ж5: смена мира полностью сбрасывает журнал (координаты нового мира — не доказательство)
        var journal5 = new DependencyRemovalJournal(60f);
        journal5.Record(new[] { "3|0,0,3" }, 1L, 10f);
        journal5.BindWorld("world-B", 15f);
        Check("Ж5 смена мира очищает записи", !journal5.TryGetRecent("3|0,0,3", 16f, out _));
        journal5.BindWorld("world-B", 20f);
        journal5.Record(new[] { "3|0,0,3" }, 2L, 25f);
        Check("Ж5 тот же мир — записи живут", journal5.TryGetRecent("3|0,0,3", 30f, out _));

        // ===== ПЛАНИРОВЩИК ЗАПРОСОВ (клиент) =====

        // П1: due-ключ -> запрос; вторая попытка сразу — лимит частоты
        var h1 = new SchedulerHarness();
        h1.Scheduler.TrackWaiting(new[] { "1|0,0,1", "2|0,0,2" });
        Check("П1 due-ключи дают запрос",
            h1.Scheduler.TryBeginQuery("world-A", out int rid1, out string[] keys1)
            && rid1 == 1 && keys1.Length == 2);
        Check("П1 min-interval: сразу второй запрос запрещён",
            !h1.Scheduler.TryBeginQuery("world-A", out _, out _));

        // П2: эхо мира: чужой worldId игнорируется, запрос остаётся в полёте
        Check("П2 чужой worldId — ответ игнорируется",
            !h1.Scheduler.HandleStatus(rid1, "world-OTHER", keys1,
                new byte[] { DependencyQueryScheduler.StatusNotFoundAtCheck, DependencyQueryScheduler.StatusNotFoundAtCheck }, null));

        // П3: NoAnswer — таймаут без вердикта; бэкофф 20с, при повторе удваивается
        h1.Clock.Now += DependencyQueryScheduler.InFlightTimeoutSeconds + 0.1f;
        h1.Scheduler.Tick();
        Check("П3 NoAnswer посчитан, запрос сброшен", h1.Scheduler.NoAnswers == 1 && h1.Scheduler.QueriesSent == 1);
        h1.Clock.Now += DependencyQueryScheduler.MinIntervalSeconds + 0.1f;
        Check("П3 до бэкоффа (20с) — не due", !h1.Scheduler.TryBeginQuery("world-A", out _, out _));
        h1.Clock.Now += 15f;
        Check("П3 после бэкоффа ключ снова due",
            h1.Scheduler.TryBeginQuery("world-A", out int rid3, out _) && h1.Scheduler.QueriesSent == 2);
        h1.Clock.Now += DependencyQueryScheduler.InFlightTimeoutSeconds + 0.1f;
        h1.Scheduler.Tick();
        Check("П3 повторный NoAnswer — бэкофф удвоился (40с)", h1.Scheduler.NoAnswers == 2);
        h1.Clock.Now += 39.9f;
        Check("П3 до удвоенного бэкоффа — не due", !h1.Scheduler.TryBeginQuery("world-A", out _, out _));
        h1.Clock.Now += 0.1f + DependencyQueryScheduler.MinIntervalSeconds;
        Check("П3 после удвоенного бэкоффа — due",
            h1.Scheduler.TryBeginQuery("world-A", out int rid4, out string[] keys4)
            && h1.Scheduler.QueriesSent == 3);

        // П4: NotFoundAtCheck — остаёмся в ожидании, повтор реже (60с), не терминально
        Check("П4 NotFound принят по эху",
            h1.Scheduler.HandleStatus(rid4, "world-A", keys4,
                new byte[] { DependencyQueryScheduler.StatusNotFoundAtCheck, DependencyQueryScheduler.StatusNotFoundAtCheck }, null));
        h1.Clock.Now += 59f;
        Check("П4 до 60с — повтор запрещён", !h1.Scheduler.TryBeginQuery("world-A", out _, out _));
        h1.Clock.Now += 1.1f;
        Check("П4 после 60с — повтор разрешён, терминалов нет",
            h1.Scheduler.TryBeginQuery("world-A", out _, out _) && h1.Terminals.Count == 0);

        // П5: ExistsAtCheck — только факт ответа: запрошен ресинк именно этой зависимости, ключ снова due через 30с
        var h5 = new SchedulerHarness();
        h5.Scheduler.TrackWaiting(new[] { "5|1,1,1" });
        h5.Scheduler.TryBeginQuery("world-A", out int rid5, out string[] keys5);
        Check("П5 Exists принят",
            h5.Scheduler.HandleStatus(rid5, "world-A", keys5,
                new byte[] { DependencyQueryScheduler.StatusExistsAtCheck }, null));
        Check("П5 ресинк запрошен ровно один раз", h5.Resyncs.Count == 1 && h5.Resyncs[0] == "5|1,1,1");
        h5.Clock.Now += 29f;
        Check("П5 до 30с — не due", !h5.Scheduler.TryBeginQuery("world-A", out _, out _));
        h5.Clock.Now += 1.1f;
        Check("П5 через 30с — снова due (страховка потерянного ресинка)",
            h5.Scheduler.TryBeginQuery("world-A", out _, out _));

        // П6: AuthoritativelyRemoved — терминальный исход с worldSeq, ключ больше никогда не опрашивается
        var h6 = new SchedulerHarness();
        h6.Scheduler.TrackWaiting(new[] { "6|2,2,2", "6|3,3,3" });
        h6.Scheduler.TryBeginQuery("world-A", out int rid6, out string[] keys6);
        Check("П6 Removed принят",
            h6.Scheduler.HandleStatus(rid6, "world-A", keys6,
                new byte[] { DependencyQueryScheduler.StatusAuthoritativelyRemoved, DependencyQueryScheduler.StatusNotFoundAtCheck },
                new long[] { 77L, 0L }));
        Check("П6 терминал отдан ровно один раз с worldSeq",
            h6.Terminals.Count == 1 && h6.Terminals[0].key == "6|2,2,2" && h6.Terminals[0].worldSeq == 77L);
        h6.Clock.Now += 10000f;
        // продовая связка: терминальная запись удалена из registry — ключ исчезает из waiting
        h6.Scheduler.TrackWaiting(new[] { "6|3,3,3" });
        Check("П6 терминальный ключ исключён из следующего запроса",
            h6.Scheduler.TryBeginQuery("world-A", out int rid6b, out string[] keys6b)
            && keys6b.Length == 1 && keys6b[0] == "6|3,3,3");
        h6.Scheduler.HandleStatus(rid6b, "world-A", keys6b,
            new byte[] { DependencyQueryScheduler.StatusNotFoundAtCheck }, null);

        // П10: воскрешение — НОВАЯ запись на той же позиции снова опрашивает ключ
        // (журнал хоста мог пополниться/устареть; вердикт не кэшируется навсегда)
        h6.Clock.Now += DependencyQueryScheduler.NotFoundRetrySeconds + 1f;
        h6.Scheduler.TrackWaiting(new[] { "6|2,2,2" });
        Check("П10 терминальный ключ, вернувшийся в ожидание, снова due",
            h6.Scheduler.TryBeginQuery("world-A", out _, out string[] keys10)
            && keys10.Length == 1 && keys10[0] == "6|2,2,2");

        // П7: InvalidReference — терминальный исход без worldSeq
        var h7 = new SchedulerHarness();
        h7.Scheduler.TrackWaiting(new[] { "garbage" });
        h7.Scheduler.TryBeginQuery("world-A", out int rid7, out string[] keys7);
        h7.Scheduler.HandleStatus(rid7, "world-A", keys7,
            new byte[] { DependencyQueryScheduler.StatusInvalidReference }, null);
        Check("П7 InvalidReference — терминал",
            h7.Terminals.Count == 1 && h7.Terminals[0].status == DependencyQueryScheduler.StatusInvalidReference);

        // П8: RequestId-эхо: ответ на чужой/поздний запрос игнорируется
        var h8 = new SchedulerHarness();
        h8.Scheduler.TrackWaiting(new[] { "8|0,0,8" });
        h8.Scheduler.TryBeginQuery("world-A", out int rid8, out string[] keys8);
        Check("П8 чужой requestId игнорируется",
            !h8.Scheduler.HandleStatus(rid8 + 100, "world-A", keys8,
                new byte[] { DependencyQueryScheduler.StatusAuthoritativelyRemoved }, null)
            && h8.Terminals.Count == 0);

        // П9: TrackWaiting синхронизирует множество: исчезнувший ключ перестаёт опрашиваться,
        //     в полёте — защищён; терминальный ключ, вернувшийся в ожидание, снова опрашивается
        var h9 = new SchedulerHarness();
        h9.Scheduler.TrackWaiting(new[] { "9|0,0,9", "9|1,1,9" });
        h9.Scheduler.TryBeginQuery("world-A", out int rid9, out _);
        h9.Scheduler.TrackWaiting(new[] { "9|0,0,9" });
        h9.Scheduler.HandleStatus(rid9, "world-A", new[] { "9|0,0,9", "9|1,1,9" },
            new byte[] { DependencyQueryScheduler.StatusNotFoundAtCheck, DependencyQueryScheduler.StatusNotFoundAtCheck }, null);
        h9.Clock.Now += 61f;
        h9.Scheduler.TrackWaiting(new[] { "9|0,0,9" });
        Check("П9 исчезнувший ключ не опрашивается",
            h9.Scheduler.TryBeginQuery("world-A", out _, out string[] keys9b) && keys9b.Length == 1 && keys9b[0] == "9|0,0,9");

        // П11: Reset — межсессионный сброс: брошенный in-flight, частотный лимит и счётчики
        //      прошлой сессии не переживают переподключение (сценарий: хост пропал до ответа)
        var h11 = new SchedulerHarness();
        h11.Scheduler.TrackWaiting(new[] { "11|0,0,11" });
        Check("П11 запрос старой сессии ушёл в полёт",
            h11.Scheduler.TryBeginQuery("world-A", out int rid11, out _));
        h11.Scheduler.Reset();
        Check("П11 отслеживаемые ключи сброшены", h11.Scheduler.TrackedCount == 0);
        // тот же ключ вернулся в новой сессии (переподключение к тому же миру):
        // должен опрашиваться немедленно, а не ждать 10с таймаута старого полёта
        // и 5с частотного лимита прошлого запроса
        h11.Scheduler.TrackWaiting(new[] { "11|0,0,11" });
        Check("П11 после сброса ключ опрашивается немедленно",
            h11.Scheduler.TryBeginQuery("world-B", out int rid11b, out string[] keys11b)
            && rid11b != rid11 && keys11b.Length == 1 && keys11b[0] == "11|0,0,11");
        Check("П11 счётчики обнулены (QueriesSent считает только новый запрос)",
            h11.Scheduler.QueriesSent == 1 && h11.Scheduler.NoAnswers == 0);
        Check("П11 ответ старой сессии игнорируется",
            !h11.Scheduler.HandleStatus(rid11, "world-A", new[] { "11|0,0,11" },
                new byte[] { DependencyQueryScheduler.StatusAuthoritativelyRemoved }, null)
            && h11.Terminals.Count == 0);

        // ===== СВЯЗКА: registry + планировщик (терминальный исход удаляет recovery-запись) =====

        // С1: recovery-запись отдаёт свои ключи планировщику; терминал убирает её из registry
        var clockC = new FakeClock { Now = 500f };
        DependencyRegistry registry = new DependencyRegistry(_ => false, clockC.Tick);
        registry.MarkRecovery("opC", new[]
        {
            new DependencyRegistry.DependencyRef { Ref = new BuildingRefDto { AssetId = 12, X = 1, Y = 0, Z = 2 }, Kind = DependencyRegistry.DepKind.Building }
        });
        List<string> waitingKeys = registry.RecoveryRemainingKeys();
        Check("С1 recovery-ключ виден планировщику",
            waitingKeys != null && waitingKeys.Count == 1 && waitingKeys[0].Contains("12|"));
        List<string> jsonsWaiting = registry.RecoveryJsonsWaitingKey(waitingKeys[0]);
        Check("С1 запись найдена по ключу", jsonsWaiting != null && jsonsWaiting.Count == 1 && jsonsWaiting[0] == "opC");
        Check("С1 терминальное удаление записи", registry.RemoveByJson("opC") && registry.WaitingCount == 0);
        Check("С1 после удаления ключей нет", registry.RecoveryRemainingKeys() == null);

        Console.WriteLine(_failed == 0
            ? "DEPENDENCY RECOVERY (Этап 2): 0 failures"
            : $"DEPENDENCY RECOVERY (Этап 2): {_failed} failures");
        return _failed;
    }
}
