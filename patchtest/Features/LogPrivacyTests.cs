using System;
using VoxelTycoonMP.Net;

namespace PatchTest;

internal static class LogPrivacyTests
{
    private static int _failed;

    // общий лог уходит другому человеку: от пути не должно остаться ни куска, от адреса тоже
    internal static int Run()
    {
        _failed = 0;
        Console.WriteLine("== LOG PRIVACY ==");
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
        Console.WriteLine(_failed == 0 ? "LOG PRIVACY OK" : "LOG PRIVACY FAILED: " + _failed);
        return _failed;
    }

    private static void Check(string what, bool ok)
    {
        if (!ok) _failed++;
        Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
    }
}
