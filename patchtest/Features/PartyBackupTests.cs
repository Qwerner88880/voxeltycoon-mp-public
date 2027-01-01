using System;
using System.IO;
using System.Linq;
using System.Threading;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Запасные копии партии: снимаются и возвращаются целиком, не переполняют диск и не трогают нынешний сейв.
internal static class PartyBackupTests
{
    private const long Plenty = long.MaxValue;

    private static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static int _failed;

    private static void Check(string name, bool condition)
    {
        Console.WriteLine($"{(condition ? "PASS" : "FAIL")} {name}");
        if (!condition) _failed++;
    }

    public static int Run()
    {
        _failed = 0;
        string root = Path.Combine(Path.GetTempPath(), "vtmp-backups-" + Guid.NewGuid().ToString("N"));
        try
        {
            CheckRoundTrip(Path.Combine(root, "a"));
            CheckHistoryIsSpread(Path.Combine(root, "b"));
            CheckLimits(Path.Combine(root, "c"));
            CheckSaveWaitsForReader();
            CheckReplaceKeepsOldFile(Path.Combine(root, "d"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        Console.WriteLine(_failed == 0 ? "PARTY BACKUPS OK" : $"PARTY BACKUPS FAILED: {_failed}");
        return _failed;
    }

    private static (string Saves, string Backups, string Slot) Party(string root, string name, string world)
    {
        string saves = Directory.CreateDirectory(Path.Combine(root, "saves")).FullName;
        string slot = Path.Combine(saves, name);
        File.WriteAllText(slot, world);
        File.WriteAllText(slot + ".mpmeta.json", "rules of " + world);
        return (saves, Path.Combine(root, "backups"), slot);
    }

    // Антивирус держит новый файл, и поставить его на место нельзя: прежний обязан остаться целым.
    private static void CheckReplaceKeepsOldFile(string root)
    {
        string path = Path.Combine(Directory.CreateDirectory(root).FullName, "world.sav");
        AtomicFile.Write(path, new byte[] { 1, 2, 3 });
        Check("REPLACE: the first write creates the file", File.ReadAllBytes(path).SequenceEqual(new byte[] { 1, 2, 3 }));
        AtomicFile.Write(path, new byte[] { 4, 5 });
        Check("REPLACE: the next write replaces it whole", File.ReadAllBytes(path).SequenceEqual(new byte[] { 4, 5 }));
        Check("REPLACE: no temporary file is left", !File.Exists(path + ".tmp"));

        string temp = path + ".tmp";
        File.WriteAllBytes(temp, new byte[] { 6 });
        bool failed = false;
        using (new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try
            {
                AtomicFile.Replace(temp, path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed = true;
            }
        }
        Check("REPLACE: a busy new file fails the replacement", failed);
        Check("REPLACE: the old file survives the failure", File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(new byte[] { 4, 5 }));
    }

    private static void CheckRoundTrip(string root)
    {
        var (saves, backups, slot) = Party(root, "mp_abc.sav", "old");
        Check("BACKUP: nothing yet, a copy is due", PartyBackups.IsDue(backups, "mp_abc.sav", Start));
        PartyBackups.Create(slot, backups, Start, Plenty);
        Check("BACKUP: next guest a minute later makes no copy", !PartyBackups.IsDue(backups, "mp_abc.sav", Start.AddMinutes(1)));
        Check("BACKUP: due again after the interval", PartyBackups.IsDue(backups, "mp_abc.sav", Start + PartyBackups.MinInterval));
        Check("BACKUP: another party is due at once", PartyBackups.IsDue(backups, "mp_other.sav", Start));
        File.WriteAllText(slot, "new");
        File.WriteAllText(slot + ".mpmeta.json", "rules of new");

        var copy = PartyBackups.ListFor(backups, "mp_abc.sav").Single();
        string first = PartyBackups.Restore(copy, saves);
        string second = PartyBackups.Restore(copy, saves);
        Check("BACKUP: restored world is the old one", File.ReadAllText(Path.Combine(saves, first)) == "old");
        Check("BACKUP: rules come back with the world", File.ReadAllText(Path.Combine(saves, first + ".mpmeta.json")) == "rules of old");
        Check("BACKUP: the current save is untouched", File.ReadAllText(slot) == "new");
        Check("BACKUP: restoring twice overwrites nothing", first != second && File.Exists(Path.Combine(saves, second)));
        Check("BACKUP: no half-written files left", !Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories).Any());

        string unfinished = Path.Combine(backups, "mp_abc", "20260101-110000.sav.tmp");
        File.WriteAllText(unfinished, "half");
        PartyBackups.Create(slot, backups, Start.AddMinutes(30), Plenty);
        Check("BACKUP: a copy cut short by closing the game is removed", !File.Exists(unfinished));

        PartyBackups.Create(Path.Combine(saves, first), backups, Start.AddHours(1), Plenty);
        string third = PartyBackups.Restore(PartyBackups.ListFor(backups, first).Single(), saves);
        Check("BACKUP: names do not grow with every restore", third.Split("_back").Length == 2);
    }

    private static void CheckHistoryIsSpread(string root)
    {
        var (_, backups, slot) = Party(root, "mp_abc.sav", "w");
        DateTime now = Start;
        for (int i = 0; i < 144; i++, now = now.AddMinutes(10))
        {
            PartyBackups.Create(slot, backups, now, Plenty);
        }
        var ages = PartyBackups.ListFor(backups, "mp_abc.sav").Select(copy => (now.AddMinutes(-10) - copy.SavedAtUtc).TotalMinutes).ToList();
        Console.WriteLine("  ages, minutes: " + string.Join(" ", ages));
        Check("BACKUP: the number of copies is limited", ages.Count == PartyBackups.KeepPerParty);
        Check("BACKUP: the newest copy is kept", ages[0] == 0);
        Check("BACKUP: a recent copy is kept", ages.Any(age => age > 0 && age <= 60));
        Check("BACKUP: a copy hours old is kept", ages.Any(age => age >= 120 && age <= 900));
        Check("BACKUP: the oldest copy is kept", ages.Last() == 1430);
    }

    private static void CheckLimits(string root)
    {
        var (_, backups, slot) = Party(root, "mp_abc.sav", new string('x', 1000));
        Check("BACKUP: no copy on a nearly full disk", PartyBackups.Create(slot, backups, Start, PartyBackups.MinFreeBytes) == null
            && PartyBackups.List(backups).Count == 0);
        PartyBackups.Create(slot, backups, Start, Plenty);
        PartyBackups.Create(slot, backups, Start.AddHours(1), Plenty);
        PartyBackups.TrimTotal(backups, 1500);
        Check("BACKUP: over the total limit the oldest goes", PartyBackups.List(backups).Single().SavedAtUtc == Start.AddHours(1));
        PartyBackups.TrimTotal(backups, 10);
        Check("BACKUP: the last copy always stays", PartyBackups.List(backups).Count == 1);
        File.WriteAllText(Path.Combine(backups, "mp_abc", "notes.sav"), "foreign");
        Check("BACKUP: foreign files are not listed", PartyBackups.List(backups).Count == 1);
    }

    private static void CheckSaveWaitsForReader()
    {
        using var reading = new ManualResetEventSlim();
        bool finished = false;
        var reader = new Thread(() => SaveFileGate.Read(() =>
        {
            reading.Set();
            Thread.Sleep(150);
            finished = true;
            return 0;
        }));
        reader.Start();
        reading.Wait();
        bool entered = SaveFileGate.EnterSave();
        Check("BACKUP: the save waits for a background reader", entered && finished);
        SaveFileGate.ExitSave(entered);
        reader.Join();
        Check("BACKUP: the gate is free after the save", SaveFileGate.Read(() => 1) == 1);
    }
}
