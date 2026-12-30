using System;
using System.Collections.Generic;
using System.Linq;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace PatchTest;

// «Идеал» передачи: дрейф мировых часов + живость пиров + бинарный батч груза.
internal static class NetHealthTests
{
    private static int _failed;

    private static string ReadShared(string path)
    {
        // как tail/notepad: активный файл открыт писателем — читаем с ReadWrite share
        using var fs = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite);
        using var sr = new System.IO.StreamReader(fs);
        return sr.ReadToEnd();
    }

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    public static int Run()
    {
        _failed = 0;

        // ===== Дрейф часов =====
        // Д1: нет базовой линии — решения нет (мёртвая зона/нет погони вслепую)
        var d1 = new WorldClockDrift();
        Check("Д1 без базовой линии коррекций нет", d1.Decide(0.5, force: false, 100f) == 0.0);

        // Д2: большая ошибка — полный шаг (как раньше), независимо от базовой линии
        d1.Observe(2.5, 100f);
        Check("Д2 |err|>1 — полный шаг", Math.Abs(d1.Decide(2.5, false, 100f) - 2.5) < 1E-9);
        Check("Д2 force — полный шаг на любой ошибке", Math.Abs(d1.Decide(0.2, true, 101f) - 0.2) < 1E-9);

        // Д3: мёртвая зона — ноль
        Check("Д3 мёртвая зона (0.03) — ноль", d1.Decide(0.03, false, 102f) == 0.0);

        // Д4: постоянный дрейф: ошибка растёт на 0.1 мир-сек за реал-сек;
        //     оценка сходится к ~0.1, погоня уменьшает ошибку, не перелетая ноль
        var d4 = new WorldClockDrift();
        float t = 0f;
        double err = 0.0;
        d4.Observe(err, t);
        for (int i = 0; i < 120; i++)   // 120 heartbeat'ов по 3с = 6 минут
        {
            t += 3f;
            err += 0.3;                  // +0.3 мир-сек за 3 реал-сек = 0.1/с
            d4.Observe(err, t);
            double delta = d4.Decide(err, false, t);
            err -= delta;                // применили коррекцию
            if (Math.Abs(err) < 0.001) err = 0.0;
        }
        Check("Д4 погоня сводит постоянный дрейф к нулю (без шагов)", Math.Abs(err) < 0.2);
        Check("Д4 оценка скорости дрейфа ~0.1/с", Math.Abs(d4.RatePerSecond - 0.1) < 0.03);
        Check("Д4 не перелетает (err не сменил знак сильно)", err > -0.05);

        // Д5: сброс
        d4.Reset();
        Check("Д5 Reset", !d4.HasBaseline && d4.RatePerSecond == 0.0);

        // ===== Живость пиров =====
        var m1 = new PeerLivenessMonitor(timeoutSeconds: 30f);
        m1.NoteConnected(7, 100f);
        m1.NoteConnected(9, 100f);
        Check("Ж1 свежие пиры живы", (m1.DeadPeers(129f)?.Count ?? 0) == 0);
        m1.NoteReceived(7, 120f);
        // DeadPeers возвращает null при отсутствии мёртвых — проверяем null-безопасно, чтобы регрессия «9 жив» дала FAIL, а не краш
        Check("Ж2 пир без кадров 30с+ мёртв", (m1.DeadPeers(131f)?.Contains(9) ?? false) && !(m1.DeadPeers(131f)?.Contains(7) ?? false));
        m1.NoteGone(9);
        Check("Ж3 NoteGone снимает мониторинг (9 уходит, 7 жив на 129)", (m1.DeadPeers(129f)?.Count ?? 0) == 0);
        Check("Ж4 IdleSeconds считается", Math.Abs(m1.IdleSeconds(7, 150f) - 30f) < 0.01f && m1.IdleSeconds(123, 150f) == 0f);

        // ===== Бинарный батч груза: round-trip =====
        var spawns = new[]
        {
            new CargoBatchBinary.SpawnEntry { SeqId = 1, ItemId = 42, Position = 0.25f,
                Connection = new TrackRefDto { AssetId = 77, X = -5, Y = 3, Z = -100, Rotation = 2, ConnectionIndex = 1 },
                SegmentKey = "77|-5,3,-100", Rev = 123L },
            new CargoBatchBinary.SpawnEntry { SeqId = int.MaxValue, ItemId = 1, Position = 99.5f,
                Connection = new TrackRefDto { AssetId = 999999, X = int.MinValue + 1, Y = 0, Z = int.MaxValue, Rotation = 0, ConnectionIndex = 3 },
                SegmentKey = "999999|-2147483647,0,2147483647", Rev = long.MaxValue },
        };
        var despawns = new[]
        {
            new CargoBatchBinary.DespawnEntry { SeqId = 5, SegmentKey = "77|-5,3,-100", Rev = 124L },
            new CargoBatchBinary.DespawnEntry { SeqId = 6, SegmentKey = null, Rev = 0L },
        };
        byte[] packed = CargoBatchBinary.Pack(spawns, despawns);
        bool ok = CargoBatchBinary.TryUnpack(packed, out var s2, out var d2);
        Check("Б1 round-trip распаковался", ok && s2.Length == 2 && d2.Length == 2);
        Check("Б1 спавн: все поля (id/item/pos/conn/ключ/rev)",
            s2[0].SeqId == 1 && s2[0].ItemId == 42 && Math.Abs(s2[0].Position - 0.25f) < 1E-6f
            && s2[0].Connection.AssetId == 77 && s2[0].Connection.X == -5 && s2[0].Connection.Y == 3 && s2[0].Connection.Z == -100
            && s2[0].Connection.Rotation == 2 && s2[0].Connection.ConnectionIndex == 1
            && s2[0].SegmentKey == "77|-5,3,-100" && s2[0].Rev == 123L);
        Check("Б1 граничные значения (int/long max, min)",
            s2[1].SeqId == int.MaxValue && s2[1].Rev == long.MaxValue
            && s2[1].Connection.X == int.MinValue + 1 && s2[1].Connection.Z == int.MaxValue);
        Check("Б1 деспавн: поля + null-ключ → пустая строка",
            d2[0].SeqId == 5 && d2[0].SegmentKey == "77|-5,3,-100" && d2[0].Rev == 124L
            && d2[1].SeqId == 6 && d2[1].SegmentKey == "" && d2[1].Rev == 0L);
        int jsonEstimate = 2 * 130 + 2 * 60;
        Check($"Б1 размер: {packed.Length}Б против ~{jsonEstimate}Б JSON-оценки", packed.Length < jsonEstimate);

        // Б2: пустой батч
        byte[] packedEmpty = CargoBatchBinary.Pack(null, null);
        Check("Б2 пустой батч round-trip", CargoBatchBinary.TryUnpack(packedEmpty, out var s3, out var d3)
            && s3.Length == 0 && d3.Length == 0);

        // Б3: CanPack отклоняет длинный ключ (фолбэк на JSON)
        var longKey = new string('a', 300);
        Check("Б3 длинный ключ не пакуется (JSON-фолбэк)",
            !CargoBatchBinary.CanPack(new[] { new CargoBatchBinary.SpawnEntry { SegmentKey = longKey, Connection = new TrackRefDto() } }, null));

        // Б4: мусор не распаковывается
        Check("Б4 битый буфер отклонён", !CargoBatchBinary.TryUnpack(new byte[] { 9, 1, 2, 3 }, out _, out _));

        // ===== ФС: файловый сток логов (headless через переопределения) =====
        string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vtmp-logtest-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        try
        {
            MpLog.ResetFileSinkForTests();
            MpLog.LogDirectoryOverride = tempDir;
            MpLog.MaxFileBytesOverride = 300L; // ротация каждые ~6 строк
            MpLog.Info("fs-probe-info");
            MpLog.Dbg("fs-probe-dbg");
            MpLog.Error("fs-probe-error");
            string[] files = System.IO.Directory.GetFiles(tempDir, "mp-*.log");
            Check("ФС1 файл создан", files.Length >= 1);
            string all = "";
            foreach (string f in files) all += ReadShared(f);
            Check("ФС1 Info/Dbg/Error все в файле (полный уровень без маркеров)",
                all.Contains("fs-probe-info") && all.Contains("VERBOSE fs-probe-dbg") && all.Contains("ERROR fs-probe-error"));
            Check("ФС1 заголовок сессии с версией/протоколом",
                all.Contains("=== VoxelTycoonMP session") && all.Contains("proto="));
            for (int i = 0; i < 200; i++)
            {
                MpLog.Info("fs-fill-" + i + "-0123456789012345678901234567890123456789");
            }
            string[] after = System.IO.Directory.GetFiles(tempDir, "mp-*.log");
            Check("ФС2 ротация держит <=4 файлов (было " + after.Length + ")", after.Length <= 4 && after.Length >= 2);
            string lastContent = "";
            foreach (string f2 in after) lastContent += ReadShared(f2);
            Check("ФС2 свежие строки живы после ротации", lastContent.Contains("fs-fill-199"));
        }
        finally
        {
            MpLog.LogDirectoryOverride = null;
            MpLog.MaxFileBytesOverride = 0L;
            MpLog.ResetFileSinkForTests();
            try { System.IO.Directory.Delete(tempDir, recursive: true); }
            catch (Exception ex)
            {
                // не глотаем молча: остаток vtmp-logtest-* в %TEMP% должен быть виден в выводе теста
                Console.WriteLine("note: temp folder not removed: " + tempDir + " (" + ex.Message + ")");
            }
        }

        CheckFaultLogging();

        Console.WriteLine(_failed == 0
            ? "NET HEALTH (ideal transfer): 0 failures"
            : $"NET HEALTH (ideal transfer): {_failed} failures");
        return _failed;
    }

    private static void Throwing() => throw new InvalidOperationException("fault-probe");

    // ===== СБ: проглоченные сбои видны в логе, повторы прорежены =====
    private static void CheckFaultLogging()
    {
        string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vtmp-faulttest-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        string mark = Guid.NewGuid().ToString("N");
        try
        {
            MpLog.ResetFileSinkForTests();
            MpLog.LogDirectoryOverride = tempDir;
            for (int i = 0; i < 150; i++)
            {
                try
                {
                    Throwing();
                }
                catch (Exception ex)
                {
                    MpLog.WorldFault("World" + mark, ex);
                    MpLog.Swallowed("Quiet" + mark, ex);
                }
            }
            string all = string.Concat(System.IO.Directory.GetFiles(tempDir, "mp-*.log").Select(ReadShared));
            string[] lines = all.Split('\n');
            string[] world = lines.Where(l => l.Contains("WORLD-FAULT World" + mark)).ToArray();
            string[] quiet = lines.Where(l => l.Contains("SWALLOWED Quiet" + mark)).ToArray();
            Check("СБ1 сбой мира пишется как ERROR", world.Length > 0 && world.All(l => l.Contains("ERROR WORLD-FAULT")));
            Check("СБ2 150 повторов = 3 строки (1, 10, 100)", world.Length == 3 && quiet.Length == 3);
            Check("СБ3 в повторах есть счётчик", world.Length == 3 && world[2].Contains("100") && quiet.Length == 3 && quiet[2].Contains("100"));
            Check("СБ4 стек пишется один раз", lines.Count(l => l.Contains("WORLD-FAULT stack World" + mark) && l.Contains("Throwing")) == 1);
            Check("СБ5 обычный проглоченный сбой не ERROR", quiet.All(l => !l.Contains("ERROR")));
            Check("СБ6 точное число — в сводке", MpLog.SwallowedSummary().Contains("World" + mark + " x150"));
        }
        finally
        {
            MpLog.LogDirectoryOverride = null;
            MpLog.ResetFileSinkForTests();
            try
            {
                System.IO.Directory.Delete(tempDir, recursive: true);
            }
            catch (Exception ex)
            {
                Console.WriteLine("note: temp folder not removed: " + tempDir + " (" + ex.Message + ")");
            }
        }
    }
}
