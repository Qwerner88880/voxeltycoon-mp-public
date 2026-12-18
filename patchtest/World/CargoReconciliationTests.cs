using System;
using System.Collections.Generic;
using System.Linq;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Этап 3: сегментная сверка состава груза. Всё на фейковых часах и коллекциях.
internal static class CargoReconciliationTests
{
    private static int _failed;

    private sealed class FakeClock
    {
        public float Now;
        public float Tick() => Now;
    }

    private sealed class Harness
    {
        public FakeClock Clock = new FakeClock { Now = 100f };
        // сегмент -> живые локальные id (имитация _clientCargoes по connection)
        public readonly Dictionary<string, List<int>> Local = new Dictionary<string, List<int>>();
        public readonly List<int> Despawned = new List<int>();
        public readonly List<int> Spawned = new List<int>();
        public readonly List<string> AppliedEvents = new List<string>();
        public CargoSegmentReconciler Reconciler;

        public Harness()
        {
            Reconciler = new CargoSegmentReconciler(Clock.Tick,
                key => Local.TryGetValue(key, out var ids) ? new List<int>(ids) : null,
                id => { Despawned.Add(id); RemoveLocal(id); },
                e => { Spawned.Add(e.SeqId); AddLocal(e.SeqId); },
                ev => AppliedEvents.Add((ev.Despawn ? "despawn:" : "spawn:") + ev.SeqId));
        }

        private void RemoveLocal(int id)
        {
            foreach (var kv in Local) kv.Value.Remove(id);
        }

        private void AddLocal(int id)
        {
            //Fresh spawns will be counted by the next segment reconciliation via Local; here we record them for simplicity
        }

        public void SetWorld(string worldId) => MultiplayerState.WorldInstanceId = worldId;
    }

    private static CargoSnapshotAssembler.Entry E(int seqId)
    {
        return new CargoSnapshotAssembler.Entry { SeqId = seqId, ItemId = 1, Position = 0.5f };
    }

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    public static int Run()
    {
        _failed = 0;
        string savedWorld = MultiplayerState.WorldInstanceId;
        try
        {
            RunAll();
        }
        finally
        {
            MultiplayerState.WorldInstanceId = savedWorld;
        }
        Console.WriteLine(_failed == 0
            ? "CARGO RECONCILIATION (Этап 3): 0 failures"
            : $"CARGO RECONCILIATION (Этап 3): {_failed} failures");
        return _failed;
    }

    private static void RunAll()
    {
        // ===== RJ: журнал rev =====
        var journal = new SegmentRevJournal();
        Check("RJ Next инкрементирует", journal.Next("s1") == 1L && journal.Next("s1") == 2L && journal.Next("s2") == 3L);
        Check("RJ Peek без инкремента", journal.Peek("s1") == 2L && journal.Peek("s1") == 2L && journal.Peek("?") == 0L);
        journal.Reset();
        Check("RJ Reset", journal.Peek("s1") == 0L);

        // ===== SA: сборщик multipart =====
        var asm1 = new CargoSnapshotAssembler();
        asm1.AddPart(0, isFinal: true, new List<CargoSnapshotAssembler.Entry>());
        Check("SA пустой снимок (0 частей + final) полон", asm1.Complete);

        var asm2 = new CargoSnapshotAssembler();
        asm2.AddPart(0, false, new List<CargoSnapshotAssembler.Entry> { E(1) });
        Check("SA без final неполон", !asm2.Complete);
        asm2.AddPart(1, true, new List<CargoSnapshotAssembler.Entry> { E(2), E(3) });
        Check("SA полный 2 части", asm2.Complete && asm2.TakeEntries().Select(e => e.SeqId).SequenceEqual(new[] { 1, 2, 3 }));

        var asm3 = new CargoSnapshotAssembler();
        asm3.AddPart(1, true, new List<CargoSnapshotAssembler.Entry> { E(9) });
        Check("SA final раньше дыры — неполон", !asm3.Complete);
        asm3.AddPart(0, false, new List<CargoSnapshotAssembler.Entry> { E(8) });
        Check("SA дыра закрыта — полон, порядок по частям", asm3.Complete && asm3.TakeEntries()[0].SeqId == 8 && asm3.TakeEntries()[1].SeqId == 9);

        var asm4 = new CargoSnapshotAssembler();
        asm4.AddPart(0, false, new List<CargoSnapshotAssembler.Entry> { E(1) });
        asm4.AddPart(0, false, new List<CargoSnapshotAssembler.Entry> { E(99) });
        Check("SA дубль части игнорируется", !asm4.Complete);

        // ===== CR: сверщик =====
        // CR1: сверка сегмента — лишние удалены, недостающие заспавнены, общие не тронуты;
        //      события: rev<=snapRev отброшены, rev>snapRev переиграны по порядку
        var h1 = new Harness();
        h1.SetWorld("w1");
        h1.Local["segA"] = new List<int> { 1, 2, 3 };      // 1 общий, 2 общий, 3 лишний
        h1.Reconciler.OnManifest("w1", new[] { "segA" }, new long[] { 10L }, new List<string>());
        Check("CR1 стрим открыт", h1.Reconciler.StreamActive);
        Check("CR1 событие во время стрима буферизуется",
            h1.Reconciler.OnEvent("segA", new CargoEvent { Despawn = false, SeqId = 77, Rev = 11L })
            && h1.Reconciler.OnEvent("segA", new CargoEvent { Despawn = true, SeqId = 2, Rev = 5L }));
        h1.Reconciler.OnSnapshotPart("w1", "segA", snapshotId: 1, partIndex: 0, isFinal: true, rev: 10L,
            new List<CargoSnapshotAssembler.Entry> { E(1), E(2), E(4) });
        h1.Reconciler.Tick();
        Check("CR1 лишний удалён (3)", h1.Despawned.SequenceEqual(new[] { 3 }));
        Check("CR1 недостающий заспавнен (4)", h1.Spawned.SequenceEqual(new[] { 4 }));
        Check("CR1 общие не тронуты (1,2 не в Despawned/Spawned)", !h1.Despawned.Contains(1) && !h1.Despawned.Contains(2));
        Check("CR1 переигран только rev>snapRev (spawn:77), устаревший despawn:2 отброшен",
            h1.AppliedEvents.Count == 1 && h1.AppliedEvents[0] == "spawn:77");
        Check("CR1 стрим закрыт", !h1.Reconciler.StreamActive);
        Check("CR1 после закрытия события идут мимо буфера",
            !h1.Reconciler.OnEvent("segA", new CargoEvent { Despawn = true, SeqId = 1, Rev = 12L }));
        Check("CR1 статистика", h1.Reconciler.SegmentsReconciled == 1 && h1.Reconciler.ExtraRemoved == 1
            && h1.Reconciler.MissingSpawned == 1 && h1.Reconciler.EventsReplayed == 1 && h1.Reconciler.EventsDroppedStale == 1);

        // CR2: сегмент клиента вне манифеста — пустой снимок (немедленное удаление лишнего)
        var h2 = new Harness();
        h2.SetWorld("w2");
        h2.Local["onlyClient"] = new List<int> { 5, 6 };
        h2.Reconciler.OnManifest("w2", new string[] { }, new long[] { }, new List<string> { "onlyClient" });
        h2.Reconciler.Tick();
        Check("CR2 локальный сегмент вне манифеста опустошён", h2.Despawned.OrderBy(x => x).SequenceEqual(new[] { 5, 6 }) && !h2.Reconciler.StreamActive);

        // CR3: манифест чужого мира игнорируется
        var h3 = new Harness();
        h3.SetWorld("w-real");
        h3.Local["seg"] = new List<int> { 1 };
        h3.Reconciler.OnManifest("w-OTHER", new[] { "seg" }, new long[] { 5L }, null);
        Check("CR3 манифест чужого мира игнорируется", !h3.Reconciler.StreamActive);

        // CR4: multipart: бюджет 2 сверки за тик; части вразнобой
        var h4 = new Harness();
        h4.SetWorld("w4");
        h4.Local["s1"] = new List<int> { 1 };
        h4.Local["s2"] = new List<int> { 2 };
        h4.Local["s3"] = new List<int> { 3 };
        h4.Reconciler.OnManifest("w4", new[] { "s1", "s2", "s3" }, new long[] { 1L, 1L, 1L }, new List<string>());
        h4.Reconciler.OnSnapshotPart("w4", "s1", 1, 1, true, 1L, new List<CargoSnapshotAssembler.Entry> { E(11) });
        h4.Reconciler.OnSnapshotPart("w4", "s1", 1, 0, false, 1L, new List<CargoSnapshotAssembler.Entry> { E(10) });
        h4.Reconciler.OnSnapshotPart("w4", "s2", 1, 0, true, 1L, new List<CargoSnapshotAssembler.Entry>());
        h4.Reconciler.OnSnapshotPart("w4", "s3", 1, 0, true, 1L, new List<CargoSnapshotAssembler.Entry>());
        h4.Reconciler.Tick();
        Check("CR4 бюджет: ровно 2 сверки за тик", h4.Reconciler.SegmentsReconciled == 2L);
        h4.Reconciler.Tick();
        Check("CR4 остаток свёркан следующим тиком", h4.Reconciler.SegmentsReconciled == 3L && !h4.Reconciler.StreamActive);
        Check("CR4 s2 пустой снимок удалил груз", h4.Despawned.Contains(2));

        // CR5: таймаут стрима -> провал; 3 провала -> рекомендация легаси; успех гасит счётчик
        var h5 = new Harness();
        h5.SetWorld("w5");
        for (int i = 0; i < 3; i++)
        {
            h5.Reconciler.OnManifest("w5", new[] { "never" }, new long[] { 1L }, new List<string>());
            h5.Clock.Now += CargoSegmentReconciler.StreamTimeoutSeconds + 0.1f;
            h5.Reconciler.Tick();
        }
        Check("CR5 три таймаута -> легаси рекомендован", h5.Reconciler.ConsecutiveStreamFailures == 3 && h5.Reconciler.LegacyResyncRecommended);
        h5.Reconciler.Reset();
        Check("CR5 Reset сбрасывает", !h5.Reconciler.LegacyResyncRecommended);
        h5.Reconciler.OnManifest("w5", new[] { "ok" }, new long[] { 1L }, new List<string>());
        h5.Reconciler.OnSnapshotPart("w5", "ok", 2, 0, true, 1L, new List<CargoSnapshotAssembler.Entry>());
        h5.Reconciler.Tick();
        Check("CR5 успешная сверка закрывает стрим без провала", h5.Reconciler.SegmentsReconciled == 1L && h5.Reconciler.ConsecutiveStreamFailures == 0);

        // CR6: снятие части снимка чужого мира не ломает стрим
        var h6 = new Harness();
        h6.SetWorld("w6");
        h6.Reconciler.OnManifest("w6", new[] { "s" }, new long[] { 1L }, new List<string>());
        h6.Reconciler.OnSnapshotPart("w-OTHER", "s", 1, 0, true, 1L, new List<CargoSnapshotAssembler.Entry>());
        h6.Reconciler.OnSnapshotPart("w6", "s", 1, 0, true, 1L, new List<CargoSnapshotAssembler.Entry>());
        h6.Reconciler.Tick();
        Check("CR6 часть чужого мира проигнорирована, свой снимок применён", h6.Reconciler.SegmentsReconciled == 1L);

        // CR8: постстримовая верификация — ожидаемая сумма снимков; Д4 — парк опустошённого сегмента снимается
        var h8 = new Harness();
        h8.SetWorld("w8");
        // сегмент sX: хост имеет 2 (id 21,22); локальный сегмент sY пуст у хоста, но 1 груз в парк-эмуляции не считаем —
        // проверяем сумму: sX снимок 2 записи; sY (локальный) — пустой снимок
        h8.Local["sX"] = new List<int> { 21 };
        int emptiedCallback = 0;
        var reconciler8 = new CargoSegmentReconciler(h8.Clock.Tick,
            key => h8.Local.TryGetValue(key, out var ids) ? new List<int>(ids) : null,
            id => { h8.Despawned.Add(id); },
            e => { h8.Spawned.Add(e.SeqId); },
            ev => { },
            null,
            (seg, count, _) => { if (count == 0) emptiedCallback++; });
        reconciler8.OnManifest("w8", new[] { "sX" }, new long[] { 7L }, new List<string> { "sY" });
        reconciler8.OnSnapshotPart("w8", "sX", 3, 0, true, 7L, new List<CargoSnapshotAssembler.Entry> { E(21), E(22) });
        reconciler8.Tick();
        reconciler8.Tick();
        Check("CR8 ожидаемая сумма снимков = 2", reconciler8.LastStreamExpectedTotal == 2);
        Check("CR8 расхождение зафиксировано (1 лишний удалён, 1 добавлен)", reconciler8.LastStreamHadDivergence);
        Check("CR8 колбэк опустошённого сегмента (sY, 0 записей)", emptiedCallback == 1);
        Check("CR8 верификация ещё не выполнялась", reconciler8.LastStreamVerifiedAt < 0f);
        // отметку ставит не сверщик, а клиент после VerifyStreamTotals (ConveyorSync.Client);
        // здесь проверяем контракт самого сверщика: НОВЫЙ манифест обязан снять отметку
        // (OnManifest сбрасывает её в -1), иначе VerifyStreamTotals сочтёт следующий стрим
        // уже верифицированным и молча пропустит расхождение
        reconciler8.LastStreamVerifiedAt = h8.Clock.Now;
        reconciler8.OnManifest("w8", new[] { "sX2" }, new long[] { 8L }, new List<string>());
        Check("CR8 новый манифест снимает отметку верификации и открывает стрим",
            reconciler8.LastStreamVerifiedAt < 0f && reconciler8.StreamActive);

        // CR9: таймаут стрима инвалидирует ожидаемую сумму (верификации не подлежит)
        var h9 = new Harness();
        h9.SetWorld("w9");
        h9.Reconciler.OnManifest("w9", new[] { "gone" }, new long[] { 1L }, new List<string>());
        h9.Clock.Now += CargoSegmentReconciler.StreamTimeoutSeconds + 0.1f;
        h9.Reconciler.Tick();
        Check("CR9 таймаут: ожидаемая сумма = -1 (не верифицировать)", h9.Reconciler.LastStreamExpectedTotal == -1);

		// CR7: инвариант — события сегмента НЕ в стриме идут мимо (возврат false)
		var h7 = new Harness();
		Check("CR7 без стрима OnEvent всегда false",
			!h7.Reconciler.OnEvent("any", new CargoEvent { SeqId = 1, Rev = 1L }));
		h7.SetWorld("w7");
		h7.Reconciler.OnManifest("w7", new[] { "in" }, new long[] { 1L }, new List<string>());
		Check("CR7 чужой сегмент мимо, свой — в буфер",
			!h7.Reconciler.OnEvent("out", new CargoEvent { SeqId = 1, Rev = 1L })
			&& h7.Reconciler.OnEvent("in", new CargoEvent { SeqId = 2, Rev = 1L }));

		// ===== CENSUS: перепись состава — с допуском на события в пути =====
		// Счётчики хоста и клиента сняты в разные моменты: точное равенство гнало
		// полный сегментный ресинк каждые 30 с (живой прогон late8, 13.12). Допуск
		// тот же, что у постстримовой VerifyStreamTotals: max(5, 10%).
		Check("CENSUS: 500 против 525 — в допуске (5%)", ConveyorSync.CargoCensusMatches(500, 525));
		Check("CENSUS: 500 против 550 — на границе допуска (10%)", ConveyorSync.CargoCensusMatches(500, 550));
		Check("CENSUS: 500 против 551 — вне допуска", !ConveyorSync.CargoCensusMatches(500, 551));
		Check("CENSUS: 20 против 25 — малый допуск 5", ConveyorSync.CargoCensusMatches(20, 25));
		Check("CENSUS: 20 против 26 — вне малого допуска", !ConveyorSync.CargoCensusMatches(20, 26));
		Check("CENSUS: 0 против 5 — в допуске, 0 против 6 — нет",
			ConveyorSync.CargoCensusMatches(0, 5) && !ConveyorSync.CargoCensusMatches(0, 6));

		RunF041RoutedCaptureTests();
	}

	// ── F041: захват routed-грузов склада (ProductionSync/RoutedCargoCapture) ──
	// Вред: CaptureRoutedCargoes обрезал захват 48 группами МОЛЧА — клиент получал
	// неполный набор маршрутов навсегда (полный срез/ресинк шли через тот же обрез)
	// и не мог об этом узнать. Здесь — ПРОД-код: реальный RoutedCargoCapture,
	// реальный StorageEntryDto.RoutedGroupTotal, реальный MpJson-провод.
	// На дереве ДО правки набор не собирается (типа/поля нет) — это и есть красный.
	private static void RunF041RoutedCaptureTests()
	{
		Console.WriteLine("F041: routed-cargo захват склада (RoutedCargoCapture)");
		try
		{
			// лимит записи следует ЁМКОСТИ склада: групп не может быть больше, чем
			// грузов (≤ Capacity — инвариант игры), значит захват полон по построению.
			// Старый код резал всё на 48: EffectiveGroupCap(128)==48 — красный сигнал.
			Check("F041 кап = ёмкости склада (128, а не 48)",
				RoutedCargoCapture.EffectiveGroupCap(128) == 128
				&& RoutedCargoCapture.EffectiveGroupCap(48) == 48
				&& RoutedCargoCapture.EffectiveGroupCap(1) == 1);
			Check("F041 предохранитель провода при экзотической ёмкости",
				RoutedCargoCapture.EffectiveGroupCap(100000) == RoutedCargoCapture.HardGroupCap
				&& RoutedCargoCapture.EffectiveGroupCap(0) == RoutedCargoCapture.HardGroupCap);

			// полный набор легко влезает: 60 групп при ёмкости 64 — раньше обрезалось
			// в 48 без какого-либо признака
			var full = new RoutedCargoCapture(RoutedCargoCapture.EffectiveGroupCap(64));
			var fullEntry = new StorageEntryDto();
			for (int i = 0; i < 60; i++)
			{
				full.Add(routeKey: 1000L + i, sourceStation: Ref(i), targetStation: Ref(i + 500), routeIndex: i % 3, spawnTime: 10f + i);
			}
			full.CopyTo(fullEntry);
			Check("F041 60 групп при ёмкости 64 доставлены целиком (не 48)",
				fullEntry.Cargoes.Length == 60 && fullEntry.RoutedGroupTotal == 60
				&& !RoutedCargoCapture.IsPartialCapture(fullEntry));

			// слияние повторов в группу: Count растёт, SpawnTime — минимум (контракт
			// прежнего byRoute-слияния не потерян)
			full.Add(1000L, Ref(0), Ref(500), 0, 5f);
			full.Add(1000L, Ref(0), Ref(500), 0, 20f);
			var merged = new StorageEntryDto();
			full.CopyTo(merged);
			Check("F041 повторы сливаются: Count=3, SpawnTime=минимум",
				merged.Cargoes[0].Count == 3 && merged.Cargoes[0].SpawnTime == 5f);

			// обрез предохранителем — ЧЕСТНЫЙ: счётчик «всего» считает и непоместившиеся,
			// их повторы сливаются в свою группу, клиент видит частичность
			var capped = new RoutedCargoCapture(2);
			capped.Add(1L, Ref(1), Ref(2), 0, 1f);
			capped.Add(2L, Ref(3), Ref(4), 0, 2f);
			capped.Add(3L, Ref(5), Ref(6), 0, 3f);
			capped.Add(3L, Ref(5), Ref(6), 0, 4f); // повтор НЕпоместившейся группы
			var cappedEntry = new StorageEntryDto();
			capped.CopyTo(cappedEntry);
			Check("F041 обрез: в записи 2, «всего» 3 — клиент ЗНАЕТ (частичность)",
				cappedEntry.Cargoes.Length == 2 && cappedEntry.RoutedGroupTotal == 3
				&& RoutedCargoCapture.IsPartialCapture(cappedEntry));

			// семантика детектора: старый провод без счётчика (0) — ложных срабатываний
			// нет; «всего > 0, записей нет» — частичность; полное равенство — не частичность
			Check("F041 детектор: старый провод (total=0) не считается частичным",
				!RoutedCargoCapture.IsPartialCapture(new StorageEntryDto())
				&& !RoutedCargoCapture.IsPartialCapture(null)
				&& !RoutedCargoCapture.IsPartialCapture(new StorageEntryDto { RoutedGroupTotal = 7, Cargoes = new CargoEntryDto[7] }));
			Check("F041 детектор: total>0 при Cargoes=null — частичность (ноль групп довезено)",
				RoutedCargoCapture.IsPartialCapture(new StorageEntryDto { RoutedGroupTotal = 5 }));

			// провод: MpJson round-trip счётчика, компактность нуля и совместимость
			// со старым JSON без поля
			var wireEntry = new StorageEntryDto { ItemId = 9, Count = 40, RoutedGroupTotal = 100 };
			wireEntry.Cargoes = new[] { new CargoEntryDto { RouteIndex = 1, SpawnTime = 2f, Count = 3 } };
			string wire = MpJson.Serialize(wireEntry);
			var back = MpJson.Deserialize<StorageEntryDto>(wire);
			Check("F041 провод: RoutedGroupTotal переживает MpJson round-trip",
				back.RoutedGroupTotal == 100 && back.Cargoes.Length == 1
				&& RoutedCargoCapture.IsPartialCapture(back));
			Check("F041 провод: нулевой счётчик не пишется (компактность, инвариант №6)",
				!MpJson.Serialize(new StorageEntryDto { ItemId = 1 }).Contains("RoutedGroupTotal"));
			Check("F041 провод: старый JSON без счётчика читается как полный (0)",
				!RoutedCargoCapture.IsPartialCapture(MpJson.Deserialize<StorageEntryDto>("{\"ItemId\":5,\"Count\":9}")));
		}
		catch (Exception ex)
		{
			Check("F041 (без крэша): " + ex.Message, false);
		}
	}

	private static VoxelTycoonMP.Net.BuildingRefDto Ref(int x)
	{
		return new VoxelTycoonMP.Net.BuildingRefDto { AssetId = 77, X = x, Y = 0, Z = x + 1, Rotation = 0 };
	}
}
