using System;
using System.Collections.Generic;
using System.Linq;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Этап1: событийно-зависимое пробуждение. Всё на фейковых часах/делегатах.
internal static class DependencyRegistryTests
{
    private static int _failed;

    private sealed class FakeClock
    {
        public float Now;
        public float Tick() => Now;
    }

    private sealed class FakeWorld
    {
        // ключ → жив ли (реальный объект имитируется удовлетворителем)
        public HashSet<string> LiveKeys = new HashSet<string>();
        public Func<DependencyRegistry.DependencyRef, bool> Satisfier;

        public FakeWorld()
        {
            Satisfier = dep => LiveKeys.Contains(KeyOf(dep));
        }

        public static string KeyOf(DependencyRegistry.DependencyRef dep)
        {
            return ModEntry.DependencyKeyOf(dep.Ref.AssetId, dep.Ref.X, dep.Ref.Y, dep.Ref.Z);
        }
    }

    private static DependencyRegistry.DependencyRef Dep(int assetId)
    {
        return new DependencyRegistry.DependencyRef
        {
            Ref = new BuildingRefDto { AssetId = assetId, X = assetId, Y = 0, Z = assetId, Rotation = 0 },
            Kind = DependencyRegistry.DepKind.Building,
            ConnectionIndex = 0,
        };
    }

    public static int Run()
    {
        _failed = 0;

        // ---- Т1: подписка/пробуждение: один ключ закрыт — не Ready; оба — Ready РОВНО один раз ----
        var clock1 = new FakeClock { Now = 100f };
        var world1 = new FakeWorld();
        var reg1 = new DependencyRegistry(world1.Satisfier, clock1.Tick);
        reg1.Register("op1", new[] { Dep(1), Dep(2) });
        Check("T1 registered waits (not ready)", reg1.WaitingCount == 1 && reg1.ReadyCount == 0);
        reg1.NotifyKeyReady(ModEntry.DependencyKeyOf(1, 1, 0, 1), 11); // ключ 1 жив
        Check("T1 one key closed — still waiting", reg1.ReadyCount == 0);
        reg1.NotifyKeyReady(ModEntry.DependencyKeyOf(2, 2, 0, 2), 22); // ключ 2 жив
        Check("T1 both keys → Ready exactly once", reg1.ReadyCount == 1 && reg1.Wakeups == 1);
        var rec1 = reg1.DequeueReady();
        Check("T1 dequeue returns the op", rec1 != null && rec1.Json == "op1" && reg1.DequeueReady() == null);

        // ---- Т2: идемпотентность Register ----
        var clock2 = new FakeClock { Now = 0f };
        var world2 = new FakeWorld();
        var reg2 = new DependencyRegistry(world2.Satisfier, clock2.Tick);
        reg2.Register("opA", new[] { Dep(5) });
        reg2.Register("opA", new[] { Dep(5) }); // повторно — не дублирует
        Check("T2 re-register idempotent", reg2.WaitingCount == 1);
        reg2.NotifyKeyReady(ModEntry.DependencyKeyOf(5, 5, 0, 5), 55);
        Check("T2 single ready after idempotent register", reg2.ReadyCount == 1);

        // ---- Т3: владельцы ключей — удаление одного не роняет ключ другого ----
        var clock3 = new FakeClock { Now = 0f };
        var world3 = new FakeWorld();
        var reg3 = new DependencyRegistry(world3.Satisfier, clock3.Tick);
        reg3.Register("opB", new[] { Dep(7) });
        reg3.NotifyKeyReady(ModEntry.DependencyKeyOf(7, 7, 0, 7), 101); // владелец 101
        reg3.NotifyKeyReady(ModEntry.DependencyKeyOf(7, 7, 0, 7), 102); // владелец 102 (пересечение футпринтов)
        var rec3 = reg3.DequeueReady();
        Check("T3 two owners → ready", rec3 != null && rec3.Json == "opB");
        reg3.NotifyKeyGone(ModEntry.DependencyKeyOf(7, 7, 0, 7), 101); // один ушел — ключ жив
        Check("T3 key survives one owner removal (no resubscribe)",
            reg3.Resubscribed == 0);
        reg3.NotifyKeyGone(ModEntry.DependencyKeyOf(7, 7, 0, 7), 102); // все ушли — ключ мёртв
        Check("T3 all owners gone → record back to waiting",
            reg3.WaitingCount == 1 && reg3.ReadyCount == 0);

        // ---- Т4: пред-применение: перепроверка реальных объектов (satisfier сменил ответ) ----
        var clock4 = new FakeClock { Now = 0f };
        var world4 = new FakeWorld();
        var reg4 = new DependencyRegistry(world4.Satisfier, clock4.Tick);
        reg4.Register("opC", new[] { Dep(9) });
        // Ready через СОБЫТИЕ (готовность публикует только локальное применение)
        reg4.NotifyKeyReady(ModEntry.DependencyKeyOf(9, 9, 0, 9), 91);
        var rec4 = reg4.DequeueReady();
        Check("T4 ready by event", rec4 != null);
        world4.LiveKeys.Remove("9|9,0,9"); // реальный объект исчез (снесли) — в мире его больше нет
        bool canApply = reg4.TryBeginApplying(rec4);
        Check("T4 pre-apply recheck blocks stale readiness (no Handle)", !canApply && reg4.PrecheckBlocked == 1);
        Check("T4 blocked op resubscribed (waiting again)", reg4.WaitingCount == 1 && reg4.ReadyCount == 0);

        // ---- Т5: фоновая страховка: ребилд владельцев, закрытие подписок ----
        var clock5 = new FakeClock { Now = 50f };
        var world5 = new FakeWorld();
        var reg5 = new DependencyRegistry(world5.Satisfier, clock5.Tick);
        reg5.Register("opD", new[] { Dep(12) });
        reg5.BackgroundSweep(new[] { (ModEntry.DependencyKeyOf(12, 12, 0, 12), 121) });
        Check("T5 background sweep transitions satisfied op to ready", reg5.ReadyCount == 1);

        // ---- Т6: миграция флага OFF: все ждущие json перенесены, реестр пуст ----
        var clock6 = new FakeClock { Now = 0f };
        var world6 = new FakeWorld();
        var reg6 = new DependencyRegistry(world6.Satisfier, clock6.Tick);
        reg6.Register("opE", new[] { Dep(15) });
        reg6.Register("opF", new[] { Dep(16), Dep(17) });
        var flushed = reg6.FlushAllToJsonList();
        Check("T6 flag-off migration flushes ALL waiting ops without loss",
            flushed.Count == 2 && flushed.Contains("opE") && flushed.Contains("opF")
            && reg6.WaitingCount == 0 && reg6.ReadyCount == 0);

        // ---- Т7: часы парковки — бюджет после КАЖДОЙ попытки (без Sleep) ----
        int attempts = 0;
        var order7 = new List<int> { 1, 2, 3, 4, 5 };
        // прод-часы сохраняем и возвращаем: null после теста дал бы NRE любому вызову ParkedClock() в этом процессе
        var parkedClockWas = VoxelTycoonMP.ConveyorSync.ParkedClock;
        VoxelTycoonMP.ConveyorSync.ParkedClock = () => 0f; // фиксируем
        var r7 = VoxelTycoonMP.ConveyorSync.RotateParkedOrder(order7, id =>
        {
            attempts++;
            return false; // всё заблокировано
        }, 5, () => attempts >= 2); // стоп после 2-й попытки
        VoxelTycoonMP.ConveyorSync.ParkedClock = parkedClockWas;
        Check("T7 per-attempt budget: exactly 2 attempts (not 5)",
            attempts == 2 && r7.blocked == 2 && order7.Count == 5);
        Check("T7 unprocessed stays at head (3,4,5 first)", order7[0] == 3 && order7[1] == 4 && order7[2] == 5);

        // ---- Т8: Unknown-семантика: MarkUnknownAndQuery меняет состояние, не Reject ----
        // (PendingCommands требует Unity-время в Notify — проверяем чистую часть через состояние)
        // Полный интеграционный тест — в живой проверке; здесь фиксируем контракт:
        Check("T8 MarkUnknownAndQuery API exists",
            typeof(PendingCommands).GetMethod("MarkUnknownAndQuery") != null);

        // ---- Т9 (Ф1): sweep без зависимости НЕ убивает подписку ----
        var clock9 = new FakeClock { Now = 0f };
        var world9 = new FakeWorld(); // мир пуст
        var reg9 = new DependencyRegistry(world9.Satisfier, clock9.Tick);
        reg9.Register("opG", new[] { Dep(20) });
        reg9.BackgroundSweep(System.Linq.Enumerable.Empty<(string, int)>()); // зависимости нет
        Check("Ф1 sweep keeps subscription for MISSING key", reg9.WaitingCount == 1);
        reg9.NotifyKeyReady(ModEntry.DependencyKeyOf(20, 20, 0, 20), 201); // зависимость появилась
        Check("Ф1 after sweep, NotifyKeyReady still wakes the op", reg9.ReadyCount == 1 && reg9.DequeueReady()?.Json == "opG");

        // ---- Т10 (Ф2): satisfier жив, но индекс владельцев пуст → Remaining честен ----
        var clock10 = new FakeClock { Now = 0f };
        var world10 = new FakeWorld { LiveKeys = { "30|30,0,30" } }; // объект жив, события не было
        var reg10 = new DependencyRegistry(world10.Satisfier, clock10.Tick);
        reg10.Register("opH", new[] { Dep(30) });
        // По Ф2: satisfier доволен → Remaining пуст → Ready сразу (не висим без подписки)
        Check("Ф2 satisfied-by-real-check op is Ready (no empty-wait dead zone)", reg10.ReadyCount == 1);

        // ---- Т10b (Ф2): satisfier мёртв, но _keyOwners «жив» (устаревший индекс) → ждём ----
        var world10b = new FakeWorld(); // объект реально отсутствует
        var reg10b = new DependencyRegistry(world10b.Satisfier, clock10.Tick);
        reg10b.Register("opI", new[] { Dep(31) });
        reg10b.NotifyKeyReady(ModEntry.DependencyKeyOf(31, 31, 0, 31), 311); // индекс сказал «жив» (ложно)
        var rec10b = reg10b.DequeueReady(); // Ready по индексу
        bool apply10b = rec10b != null && reg10b.TryBeginApplying(rec10b);
        Check("Ф2 stale-owner-index readiness is BLOCKED by real check", !apply10b);
        Check("Ф2 blocked → resubscribed by REAL check (waiting)", reg10b.WaitingCount == 1);

        // ---- Т11 (Ф3): TTL обслуживает registry-записи ----
        var clock11 = new FakeClock { Now = 1000f };
        var world11 = new FakeWorld();
        var reg11 = new DependencyRegistry(world11.Satisfier, clock11.Tick);
        reg11.Register("opTTL", new[] { Dep(40) });
        clock11.Now = 1000f + 299f;
        var notYet = reg11.TakeExpired(300f);
        Check("Ф3 299s — not expired yet", notYet == null && reg11.WaitingCount == 1);
        clock11.Now = 1000f + 300f;
        var expired11 = reg11.TakeExpired(300f);
        Check("Ф3 300s — expired, removed from registry",
            expired11 != null && expired11.Contains("opTTL") && reg11.WaitingCount == 0);

        // ---- Т12 (Ф6-подобное): DeferApply с Kind/ConnectionIndex сохраняет точность ----
        Check("Ф4 DeferApply overload with kinds/indexes exists",
            typeof(MpOpContext).GetMethod("DeferApply", new[] { typeof(string), typeof(BuildingRefDto[]),
                typeof(DependencyRegistry.DepKind[]), typeof(int[]) }) != null);
        Check("Ф4 context fields exist",
            typeof(MpOpContext).GetField("DeferDepKinds") != null
            && typeof(MpOpContext).GetField("DeferDepConnections") != null);

        // ---- Т13 (Ф1): реальный результат преобразования — kinds/connections ----
        // MissingRefsOf с внешними TrackRefDto: kinds все TrackConnection,
        // connections = реальные ConnectionIndex каждой ссылки
        var opRefs13 = new[]
        {
            new VoxelTycoonMP.Net.TrackRefDto { AssetId = 50, X = 1, Y = 0, Z = 1, Rotation = 0, ConnectionIndex = 1 },
            new VoxelTycoonMP.Net.TrackRefDto { AssetId = 51, X = 2, Y = 0, Z = 2, Rotation = 0, ConnectionIndex = 0 }, // встроенный — исключается
        };
        var embedded13 = new[]
        {
            new VoxelTycoonMP.Net.TrackSegmentDto { AssetId = 51, X = 2, Y = 0, Z = 2, Rotation = 0 },
        };
        ModEntry.MissingRefsOf(opRefs13, embedded13, out var refs13, out var kinds13, out var conns13);
        Check("Ф1 real conversion: one external ref kept",
            refs13 != null && refs13.Length == 1 && refs13[0].AssetId == 50);
        Check("Ф1 kind = TrackConnection (not Building)",
            kinds13 != null && kinds13.Length == 1 && kinds13[0] == DependencyRegistry.DepKind.TrackConnection);
        Check("Ф1 connection index preserved from TrackRefDto",
            conns13 != null && conns13.Length == 1 && conns13[0] == 1);

        // ---- Т13b (Ф1): ToDependencyRefs с ЯВНЫМИ kinds — не читает глобальный контекст ----
        var refs13b = new[] { new BuildingRefDto { AssetId = 60, X = 1, Y = 2, Z = 3, Rotation = 0 } };
        var deps13b = ModEntry.ToDependencyRefs(refs13b,
            new[] { DependencyRegistry.DepKind.TrackConnection }, new[] { 2 });
        Check("Ф1b explicit kinds survive conversion (ignore global context)",
            deps13b[0].Kind == DependencyRegistry.DepKind.TrackConnection && deps13b[0].ConnectionIndex == 2);
        var deps13c = ModEntry.ToDependencyRefs(refs13b, null, null);
        Check("Ф1b null kinds default to Building", deps13c[0].Kind == DependencyRegistry.DepKind.Building);

        // ---- Т14 (Ф2): безусловный бюджет — сплошные провалы предпроверки ----
        // Через реальный ProcessDependencyReadyQueue нельзя (Unity); проверяем
        // контракт цикла напрямую: имитация — все предпроверки fail, время растёт
        var clock14 = new FakeClock { Now = 0f };
        var world14 = new FakeWorld();
        var reg14 = new DependencyRegistry(world14.Satisfier, clock14.Tick);
        for (int i14 = 0; i14 < 5; i14++)
        {
            reg14.RegisterWithFirstAt("opFail" + i14, new[] { Dep(70 + i14) }, 0f);
            reg14.NotifyKeyReady(ModEntry.DependencyKeyOf(70 + i14, 70 + i14, 0, 70 + i14), 700 + i14); // Ready
        }
        // имитация цикла исполнителя с безусловным бюджетом (тот же код-паттерн):
        int attempts14 = 0;
        float start14 = 0f;
        while (attempts14 < 8)
        {
            if (clock14.Now - start14 >= 0.004f) break; // БЕЗУСЛОВНО (без applied>0)
            var rec14 = reg14.DequeueReady();
            if (rec14 == null) break;
            if (!reg14.TryBeginApplying(rec14)) { attempts14++; clock14.Now += 0.002f; continue; }
            attempts14++;
        }
        Check("Ф2 unconditional budget stops on all-failed prechecks",
            attempts14 == 2 && reg14.WaitingCount == 5);

        // ---- Т15 (Ф3): RegisterWithFirstAt сохраняет возраст; TTL не начинается заново ----
        var clock15 = new FakeClock { Now = 500f };
        var world15 = new FakeWorld();
        var reg15 = new DependencyRegistry(world15.Satisfier, clock15.Tick);
        reg15.RegisterWithFirstAt("opAge", new[] { Dep(80) }, 100f); // начало 100, сейчас 500
        clock15.Now = 500f + 100f; // +100с от now, но 500 от начала
        var exp15a = reg15.TakeExpired(300f);
        Check("Ф3 original age kept: 500s-old op expired (not restarted)", exp15a != null && exp15a.Contains("opAge"));

        // ---- Т16 (Ф4): recovery-запись не истекает и просыпается при зависимости ----
        var clock16 = new FakeClock { Now = 0f };
        var world16 = new FakeWorld();
        var reg16 = new DependencyRegistry(world16.Satisfier, clock16.Tick);
        reg16.Register("opRec", new[] { Dep(90) });
        reg16.MarkRecovery("opRec", new[] { Dep(90) });
        clock16.Now = 100000f; // сколь угодно позже
        var exp16 = reg16.TakeExpired(300f);
        Check("Ф4 recovery record NEVER expires via TakeExpired", exp16 == null && reg16.WaitingCount == 1);
        reg16.NotifyKeyReady(ModEntry.DependencyKeyOf(90, 90, 0, 90), 901);
        var rec16 = reg16.DequeueReady();
        Check("Ф4 recovery record wakes when dependency arrives", rec16 != null && rec16.Json == "opRec");

        Console.WriteLine("DEPENDENCY REGISTRY: " + _failed + " failures");
        return _failed == 0 ? 0 : 1;
    }

    private static void Check(string name, bool passed)
    {
        Console.WriteLine((passed ? "PASS " : "FAIL ") + name);
        if (!passed) _failed++;
    }
}
