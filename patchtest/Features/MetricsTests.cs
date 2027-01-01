using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace PatchTest;

// Локальные показатели: гистограмма, окна, расхождение, пороги, строка и файл CSV.
internal static class MetricsTests
{
    private static int _failed;

    public static int Run()
    {
        _failed = 0;
        Histogram();
        Accumulator();
        Thresholds();
        Csv();
        Files();
        SessionEnd();
        Cost();
        Console.WriteLine(_failed == 0 ? "METRICS: ALL OK" : $"METRICS: {_failed} FAILED");
        return _failed == 0 ? 0 : 1;
    }

    private static void Histogram()
    {
        var histogram = new MetricsHistogram();
        Check("metrics: пустая гистограмма — нет значения", double.IsNaN(histogram.Mean) && double.IsNaN(histogram.Percentile(0.95)));
        for (int i = 1; i <= 100; i++)
        {
            histogram.Add(i);
        }
        double p95 = histogram.Percentile(0.95);
        Check("metrics: среднее и максимум", Math.Abs(histogram.Mean - 50.5) < 1e-9 && histogram.Max == 100);
        Check($"metrics: p95 из корзин в пределах 8% ({p95:0.0})", p95 >= 95 && p95 <= 95 * 1.081);
        histogram.Add(100000);
        Check("metrics: огромное значение не выходит за корзины", histogram.Percentile(1) == 100000);
        histogram.Reset();
        Check("metrics: сброс гистограммы", histogram.Count == 0 && histogram.Max == 0);
    }

    private static void Accumulator()
    {
        var totals = new MetricsAccumulator();
        for (int i = 0; i < 99; i++)
        {
            totals.AddFrame(100, 2, 1024);
        }
        Check("metrics: окно ещё не набрано", !totals.WindowReady);
        totals.AddFrame(150, 4, 0);
        totals.NoteSection(FrameSection.Inbox, 3);
        totals.NoteSection(FrameSection.Ui, 1);
        Check("metrics: окно набрано за 10 с", totals.WindowReady);
        var row = MetricsCsv.NewRow();
        string section = totals.TakeWindow(row, 500);
        Check("metrics: кадры окна", row[(int)Col.Frames] == 100 && row[(int)Col.Slow100] == 1 && row[(int)Col.Slow50] == 100);
        Check("metrics: самый долгий участок", section == "inbox" && row[(int)Col.SectionMaxMs] == 3);
        Check("metrics: без сверок согласие не считается", double.IsNaN(row[(int)Col.AgreePct]) && double.IsNaN(row[(int)Col.MismatchNowS]));
        Check("metrics: рост памяти не считается в первые минуты", double.IsNaN(row[(int)Col.MemGrowthMbMin]));
        var next = MetricsCsv.NewRow();
        totals.AddFrame(20, 1, 0);
        totals.TakeWindow(next, 500);
        Check("metrics: окно сброшено, итоги партии остались",
            next[(int)Col.Frames] == 1 && next[(int)Col.FrameMaxMs] == 20 && next[(int)Col.Slow50] == 0 && totals.Slow100Total == 1);

        var world = new MetricsAccumulator();
        world.NoteAgreement(false, true, 100);
        world.NoteAgreement(true, false, 30);
        world.NoteAgreement(true, true, 5);
        world.NoteAgreement(true, true, 5);
        Check("metrics: длительность расхождения", world.MismatchNowSeconds == 10 && world.MismatchMaxSeconds == 10);
        world.NoteAgreement(true, false, 60);
        world.NoteAgreement(true, true, 2);
        Check("metrics: наибольшее расхождение помнится, текущее начато заново",
            world.MismatchNowSeconds == 2 && world.MismatchMaxSeconds == 10);
        Check("metrics: доля времени в согласии", Math.Abs(world.AgreePercent - 90.0 / 102 * 100) < 1e-9);

        var growth = new MetricsAccumulator();
        double slope = double.NaN;
        for (int window = 1; window <= 90; window++)
        {
            for (int i = 0; i < 100; i++)
            {
                growth.AddFrame(100.001, 1, 0);
            }
            var values = MetricsCsv.NewRow();
            growth.TakeWindow(values, 1000 + window);
            slope = values[(int)Col.MemGrowthMbMin];
        }
        Check($"metrics: рост памяти 6 МБ/мин ({slope:0.00})", Math.Abs(slope - 6) < 0.05);

        // загрузка мира поднимает память в первые минуты, дальше только пила сборщика мусора
        var saw = new MemoryTrend();
        double early = double.NaN, flat = double.NaN;
        for (int step = 0; step < 120; step++)
        {
            double minutes = step / 6.0;
            flat = saw.Add(minutes, (minutes < 2 ? 500 : 900) + step % 7 * 20);
            early = minutes < MemoryTrend.ReadyMinutes ? flat : early;
        }
        Check($"metrics: загрузка мира и пила сборщика — не рост ({flat:0.00})", double.IsNaN(early) && Math.Abs(flat) < 0.01);
    }

    private static void Thresholds()
    {
        Check("metrics: согласие — чем больше, тем лучше", MetricsVerdict.Of(Col.AgreePct, 99.5) == Verdict.Ok
            && MetricsVerdict.Of(Col.AgreePct, 97) == Verdict.Warn && MetricsVerdict.Of(Col.AgreePct, 80) == Verdict.Bad);
        Check("metrics: пороги времени мода", MetricsVerdict.Of(Col.ModP95Ms, 3.9) == Verdict.Ok
            && MetricsVerdict.Of(Col.ModP95Ms, 4) == Verdict.Warn && MetricsVerdict.Of(Col.ModP95Ms, 8) == Verdict.Bad);
        Check("metrics: нет значения — нет оценки", MetricsVerdict.Of(Col.RttMs, double.NaN) == Verdict.None
            && MetricsVerdict.Of(Col.Frames, 1) == Verdict.None);
        var row = MetricsCsv.NewRow();
        row[(int)Col.RttMs] = 50;
        row[(int)Col.MismatchMaxS] = 500;
        Check("metrics: прошлое расхождение не портит оценку окна", MetricsVerdict.Overall(row) == Verdict.Ok);
        row[(int)Col.FrameP95Ms] = 80;
        Check("metrics: итог — худший показатель", MetricsVerdict.Overall(row) == Verdict.Bad);
    }

    private static void Csv()
    {
        var saved = Thread.CurrentThread.CurrentCulture;
        Thread.CurrentThread.CurrentCulture = new CultureInfo("ru-RU");
        try
        {
            var row = MetricsCsv.NewRow();
            row[(int)Col.TimeS] = 1.25;
            row[(int)Col.VehHardCorrections] = 7;
            string line = MetricsCsv.Format(row, "inbox", "ok");
            string[] cells = line.Split(',');
            string[] names = MetricsCsv.Header.Split(',');
            Check($"metrics: в строке столько же столбцов, сколько в заголовке ({cells.Length}/{names.Length})",
                cells.Length == names.Length && names.Length == (int)Col.Count + 2);
            Check("metrics: точка в дробях, пустые клетки, строки в конце",
                cells[0] == "1.25" && cells[1] == "" && cells[(int)Col.VehHardCorrections] == "7" && cells[cells.Length - 1] == "ok");
            Check("metrics: имена столбцов стоят на местах перечисления",
                names[(int)Col.RttMs] == "rtt_ms" && names[(int)Col.QueueInbox] == "q_inbox" && names[(int)Col.MonoUsedMb] == "mono_used_mb"
                && names[(int)Col.WsBeats] == "ws_beats" && names[(int)Col.VehHardCorrections] == "veh_hard_corrections");
            string[] personal = { "name", "steam", "player", "ip", "chat", "world", "file", "coord", "pos_x" };
            Check("metrics: личных столбцов нет",
                !names.Any(n => n.Split('_').Any(part => personal.Contains(part)) && !n.StartsWith("ws_", StringComparison.Ordinal)));
            Check("metrics: чистка отчёта не портит строку", MpLog.RedactSharedText(line) == line);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = saved;
        }
    }

    private static void Files()
    {
        string folder = Path.Combine(Path.GetTempPath(), "vtmp-metrics-" + Guid.NewGuid().ToString("N"));
        try
        {
            var row = new string('1', 400);
            long limit = MetricsCsv.Header.Length + 1000;
            var file = new MetricsFile(folder, "guest", "test mod=x game=y role=guest", limit);
            for (int i = 0; i < 40; i++)
            {
                file.Append(row);
                file.Flush();
            }
            var files = new DirectoryInfo(folder).GetFiles("metrics-*.csv");
            Check($"metrics: хранится не больше десяти файлов ({files.Length})", files.Length == MetricsFile.KeepFiles);
            Check("metrics: файл не больше предела", files.All(f => f.Length <= limit));
            string[] lines = File.ReadAllLines(file.CurrentPath);
            Check("metrics: комментарий, заголовок, строки",
                lines[0].StartsWith("# test", StringComparison.Ordinal) && lines[1] == MetricsCsv.Header && lines[2] == row);

            string zipPath = MpReportFile.Build(folder, "сведения", null);
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                Check("metrics: в отчёт кладётся один свежий файл показателей",
                    zip.Entries.Count(e => e.Name.StartsWith("metrics-", StringComparison.Ordinal)) == 1);
            }

            string off = Path.Combine(folder, "off");
            Check("metrics: с выключенной настройкой файла нет",
                MpMetrics.Record(false, null, off, "host", row) == null && !Directory.Exists(off));
            Check("metrics: настройка записи включена по умолчанию", new MpSettings.SettingsData().RecordMetrics);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void SessionEnd()
    {
        MpMetrics.Totals.AddFrame(150, 1, 0);
        MpMetrics.SlowTotals(out _, out long before);
        WorldData.EndSession();
        MpMetrics.SlowTotals(out long over50, out long over100);
        Check("metrics: данные забыты с концом сетевой игры",
            before >= 1 && over50 == 0 && over100 == 0 && MpMetrics.LastRow == null);
    }

    // своя цена за кадр: счётчики участков и гистограммы (без вызовов Unity)
    private static void Cost()
    {
        var clock = new MetricsFrameClock();
        var totals = new MetricsAccumulator();
        const int frames = 100000;
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < frames; i++)
        {
            clock.Start();
            for (var section = FrameSection.Session; section < FrameSection.Count; section++)
            {
                clock.Mark(section);
            }
            clock.Stop();
            totals.AddFrame(16.7, clock.TotalMs, 0);
            for (var section = FrameSection.Outside; section < FrameSection.Count; section++)
            {
                totals.NoteSection(section, clock.SectionMs(section));
            }
        }
        double microseconds = watch.Elapsed.TotalMilliseconds * 1000 / frames;
        Check($"metrics: своя цена за кадр {microseconds:0.00} мкс, меньше 50", microseconds < 50);
    }

    private static void Check(string name, bool passed)
    {
        Console.WriteLine((passed ? "PASS " : "FAIL ") + name);
        if (!passed) _failed++;
    }
}
