using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using VoxelTycoon.Buildings;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace PatchTest;

// То, что видит игрок: причины отказов на его языке и файл отчёта без личных данных.
internal static class PlayerPolishTests
{
    private static int _failed;

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("== PLAYER POLISH ==");
        CheckRemovalReasonsAreTranslated();
        CheckPersonalAuthorshipReason();
        CheckRedaction();
        CheckReport();
        Console.WriteLine(_failed == 0 ? "PLAYER POLISH OK" : "PLAYER POLISH FAILED: " + _failed);
        return _failed;
    }

    private static void Check(string what, bool ok)
    {
        if (!ok) _failed++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
    }

    // окно отказа показывало гостю внутренние английские строки хоста
    private static void CheckRemovalReasonsAreTranslated()
    {
        // MpStrings.Get спрашивает язык у Unity, поэтому здесь сверяются сами таблицы
        var keys = Table("_reasonIdToKey");
        var ru = Table("_ru");
        var en = Table("_en");
        string host = Source("VoxelTycoonMP", "World", "RemovalFlow", "RemovalFlow.Host.cs")
            + Source("VoxelTycoonMP", "Core", "Pipeline", "OperationImpact.cs");
        var sent = Regex.Matches(host, "(?:SendRejectedPlan\\([^\";\n]*|reportReason = |ForbiddenReasons\\.Add\\(|Forbid\\(report, ForbidReason\\.\\w+, )\\$?\"([^\"]*)\"")
            .Cast<Match>().Select(m => m.Groups[1].Value.Split(':')[0]).Concat(new[] { "not_your_build" }).Distinct().ToArray();
        Check("REASON: host reasons found (" + string.Join(", ", sent) + ")", sent.Length >= 6);
        foreach (string id in sent)
        {
            Check("REASON: '" + id + "' has text in both languages",
                keys.TryGetValue(id, out string key) && ru.ContainsKey(key) && en.ContainsKey(key));
        }
        string window = Source("VoxelTycoonMP.Ui", "Windows", "MpRemovalConfirmWindow.cs");
        Check("REASON: the window translates every reason", window.Contains("ForbiddenReasons.ConvertAll(MpStrings.Reason)"));
    }

    // отчёт и общий лог уходят другому человеку: от пути не должно остаться ни куска, от адреса тоже
    private static void CheckRedaction()
    {
        string[] paths = {
            @"E:\Games\Ivan Petrov\saves\a.sav", @"E:\Games\Ivan Petrov", @"D:/My Games/Ivan Petrov/a.sav",
            @"E:\Games\Ivan O'Petrov\a.sav", @"C:\Users\Ivan O'Petrov\a.sav", @"\\?\E:\Games\Ivan Petrov\a.sav",
            @"\\nas\My Share\Ivan Petrov\a.sav", @"\\?\UNC\nas\My Share\Ivan Petrov\a.sav",
            "/home/ivan Petrov/a.sav", "/Users/ivan Petrov/a.sav", @"%USERPROFILE%\Ivan Petrov\a.sav"
        };
        foreach (string path in paths)
        {
            Check("REDACT: nothing left of " + path, MpLog.RedactSharedText("load " + path) == "load <PATH>");
        }
        Check("REDACT: text after a quoted path stays",
            MpLog.RedactSharedText("load \"E:\\Ivan Petrov\\a.sav\" failed") == "load \"<PATH>\" failed"
            && MpLog.RedactSharedText("load 'E:\\Ivan Petrov\\a.sav' failed") == "load '<PATH>' failed");
        Check("REDACT: a path hides only its own line",
            MpLog.RedactSharedText("load E:\\Ivan Petrov\nnext line") == "load <PATH>\nnext line");
        string[] addresses = {
            "fe80::1c2d:3e4f", "fe80::1c2d:3e4f%12", "::1", "2001:db8::", "2001:db8:0:1:1:1:1:1", "::ffff:192.0.2.1",
            "[fe80::1c2d:3e4f]:7777", "[fe80::1%eth0]:7777", "192.168.1.50:7777"
        };
        foreach (string address in addresses)
        {
            Check("REDACT: address " + address, MpLog.RedactSharedText("peer " + address + " joined") == "peer <IP> joined");
        }
        Check("REDACT: address right after who=i",
            MpLog.RedactSharedText("peer who=ife80::1c2d:3e4f") == "peer who=i<IP>");
        Check("REDACT: device id from the game log",
            MpLog.RedactSharedText("deviceUniqueIdentifier: 819e9edc036e18b8742f38c3b9d901b58aba6856") == "deviceUniqueIdentifier: <ID>");
        Check("REDACT: computer name from the game log",
            MpLog.RedactSharedText("deviceName: DESKTOP-H1 PC\ndeviceType: Desktop") == "deviceName: <ID>\ndeviceType: Desktop");
        string[] plain = {
            "12:45:17.694  World ready", "[12:45:17] World ready", "Foo::Bar zone (3,-4) ratio 1:2", "http://example.com/a b",
            "Build version: 0.90.0.1", "Игра: 0.89.10.2 (Unity 6000.0.85f2)"
        };
        foreach (string line in plain)
        {
            Check("REDACT: untouched: " + line, MpLog.RedactSharedText(line) == line);
        }
    }

    private static void CheckPersonalAuthorshipReason()
    {
        bool was = Permissions.PersonalAuthorshipOnly;
        try
        {
            Permissions.PersonalAuthorshipOnly = false;
            Check("AUTHOR: without the rule it is another company",
                OwnershipPolicy.DenyReason(null, (Building)null) == "no_rights_other_company"
                && OwnershipPolicy.DenyReasonForGroup() == "no_rights_other_company");
            Permissions.PersonalAuthorshipOnly = true;
            Check("AUTHOR: an object without an author names the rule",
                OwnershipPolicy.DenyReason(null, (Building)null) == "not_your_build");
        }
        finally
        {
            Permissions.PersonalAuthorshipOnly = was;
        }
        var report = new OperationImpact.RemovalReport();
        report.ForbiddenKinds.Add(OperationImpact.ForbidReason.NotAuthor);
        Check("AUTHOR: a denied removal keeps the reason", OperationImpact.RejectCodeOf(report) == "not_your_build");
    }

    private static void CheckReport()
    {
        string folder = Path.Combine(Path.GetTempPath(), "vtmp-report-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            for (int i = 1; i <= 4; i++)
            {
                File.WriteAllText(Path.Combine(folder, "mp-2026010" + i + "-000000-1.log"), "log " + i + "\npeer 76561198012345678\n");
                File.WriteAllText(Path.Combine(folder, "report-2025010" + i + "-000000.zip"), "old");
            }
            File.WriteAllText(Path.Combine(folder, "chat.txt"), "not a log");
            const string secretPath = @"C:\Users\Foo\AppData\x.txt";
            string big = Path.Combine(folder, "mp-20260105-000000-1.log");
            WriteBig(big, secretPath);
            string built;
            // игра держит свой лог открытым на запись
            using (new FileStream(big, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            {
                built = MpReportFile.Build(folder, "summary from 192.168.1.50:7777", Path.Combine(folder, "missing.log"));
            }
            using (var zip = ZipFile.OpenRead(built))
            {
                string[] names = zip.Entries.Select(e => e.Name).ToArray();
                Check("REPORT: summary and the three newest logs only", names.SequenceEqual(new[]
                    { "info.txt", "mp-20260103-000000-1.log", "mp-20260104-000000-1.log", "mp-20260105-000000-1.log" }));
                string all = string.Concat(zip.Entries.Select(ReadAll));
                Check("REPORT: no paths, addresses or ids", !all.Contains("Foo") && !all.Contains("192.168") && !all.Contains("76561198012345678")
                    && all.Contains("<PATH>") && all.Contains("<IP>") && all.Contains("<ID>"));
                string trimmed = ReadAll(zip.GetEntry("mp-20260105-000000-1.log"));
                Check("REPORT: a long log keeps its start and end", trimmed.Contains("first line") && trimmed.Contains("last line")
                    && trimmed.Length < MpReportFile.HeadBytes + MpReportFile.TailBytes + 4096);
            }
            Check("REPORT: only three reports are kept, logs stay", Directory.GetFiles(folder, "report-*.zip").Length == 3
                && File.Exists(built) && Directory.GetFiles(folder, "mp-*.log").Length == 5);
            Check("REPORT: no unfinished file left", Directory.GetFiles(folder, "*.tmp").Length == 0);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    private static void WriteBig(string path, string secret)
    {
        var line = "12:00:00.000  " + secret + "\n";
        using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
        writer.Write("first line\n");
        for (long written = 0; written < MpReportFile.HeadBytes + MpReportFile.TailBytes + 200000; written += line.Length)
        {
            writer.Write(line);
        }
        writer.Write("last line\n");
    }

    private static string ReadAll(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static Dictionary<string, string> Table(string field)
    {
        return (Dictionary<string, string>)typeof(MpStrings).GetField(field, BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
    }

    private static string Source(params string[] path)
    {
        return File.ReadAllText(Path.Combine(FindRoot(), "src", Path.Combine(path)));
    }

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "CHANGELOG.md")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? ".";
    }
}
