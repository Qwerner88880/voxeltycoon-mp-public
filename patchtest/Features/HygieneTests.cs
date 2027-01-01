using System;
using System.Collections.Generic;
using System.IO;
using VoxelTycoon.AssetManagement;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;
using VoxelTycoonMP.Ui;

namespace PatchTest;

// РЎРІРµСЂРєР° СЂРµР»СЊРµС„Р° (РїРѕСЂРѕРі), СЂР°Р·Р±РѕСЂ TCP-Р°РґСЂРµСЃР°, С‡РёСЃС‚РєР° РѕРґРЅРѕСЂР°Р·РѕРІС‹С… СЃРµС‚РµРІС‹С… РєРѕРїРёР№ (NetCopyMarker РІРѕ РІСЂРµРјРµРЅРЅРѕР№ РїР°РїРєРµ).
internal static class HygieneTests
{
    private static int _failed;

    public static int Run()
    {
        _failed = 0;
        Terrain();
        NetCopies();
        TrustedPlayers();
        PackToggle();
        UpdateCheck();
        Console.WriteLine(_failed == 0 ? "HYGIENE: ALL OK" : $"HYGIENE: {_failed} FAILED");
        return _failed == 0 ? 0 : 1;
    }

    private static void Terrain()
    {
        Check("mod state: hash is stable and sensitive to the content", ModStateSync.HashOf(new byte[] { 1, 2, 3 }) == ModStateSync.HashOf(new byte[] { 1, 2, 3 }) && ModStateSync.HashOf(new byte[] { 1, 2, 3 }) != ModStateSync.HashOf(new byte[] { 1, 2, 4 }));
        Check("tcp address: ipv4 endpoint without the port", NetSession.TcpHostPart("26.65.116.72:7777") == "26.65.116.72");
        Check("tcp address: ipv6 endpoint without the port", NetSession.TcpHostPart("[fe80::1]:7777") == "fe80::1");
        Check("tcp address: bare host stays", NetSession.TcpHostPart("26.65.116.72") == "26.65.116.72");
        Check("terrain probe: few differences from host edits are accepted",
            TerrainTrim.ProbeAcceptable(3, 100) && TerrainTrim.ProbeAcceptable(10, 100));
        Check("terrain probe: more than 10% is a mismatch", !TerrainTrim.ProbeAcceptable(11, 100) && !TerrainTrim.ProbeAcceptable(4, 20));
    }

    private static void PackToggle()
    {
        Check("packs: local multiplayer pack is toggleable",
            MainMenuLoadedPackTracker_Patch.IsMultiplayerPackId(new LocalPackId("multiplayer_poc")));
        Check("packs: workshop multiplayer pack is toggleable",
            MainMenuLoadedPackTracker_Patch.IsMultiplayerPackId(new SteamPackId(3821840070UL)));
        Check("packs: other packs stay locked while loaded",
            !MainMenuLoadedPackTracker_Patch.IsMultiplayerPackId(new LocalPackId("other_pack"))
            && !MainMenuLoadedPackTracker_Patch.IsMultiplayerPackId(new SteamPackId(123UL)));
    }

    private static void UpdateCheck()
    {
        Check("update: newer patch version is detected", MpUpdateChecker.CompareVersions("v197", "v196") > 0);
        Check("update: equal versions match", MpUpdateChecker.CompareVersions("v196", "v196") == 0);
        Check("update: dotted version is newer", MpUpdateChecker.CompareVersions("v196.1", "v196") > 0);
        Check("update: old version is not newer", MpUpdateChecker.CompareVersions("v195", "v196") < 0);
        Check("update: zero-padded version matches", MpUpdateChecker.CompareVersions("v196.0", "v196") == 0);
        var manifest = MpUpdateChecker.ParseManifest("{\"version\":\"v197\",\"protocol\":38}");
        Check("update: manifest version is parsed", manifest.Version == "v197");
        Check("update: manifest protocol is parsed", manifest.Protocol == 38);
        var no089 = MpUpdateChecker.ParseManifestForLine("{\"version\":\"v210\",\"protocol\":38}", "0.89");
        Check("update: 0.89 has no entry in v210 root -> no update",
            no089.Version == "" && !MpUpdateChecker.IsNewerAvailable(no089, "v207.1", 37, out _));
        var next089 = MpUpdateChecker.ParseManifestForLine(
            "{\"version\":\"v210\",\"protocol\":38,\"lines\":{\"0.89\":{\"version\":\"v207.2\",\"protocol\":37}}}", "0.89");
        Check("update: 0.89 entry v207.2 is newer than v207.1",
            next089.Version == "v207.2" && next089.Protocol == 37
                && MpUpdateChecker.IsNewerAvailable(next089, "v207.1", 37, out bool mismatch089) && !mismatch089);
        var current089 = MpUpdateChecker.ParseManifestForLine(
            "{\"version\":\"v210\",\"protocol\":38,\"lines\":{\"0.89\":{\"version\":\"v207.1\",\"protocol\":37}}}", "0.89");
        Check("update: 0.89 entry v207.1 is current, not newer",
            !MpUpdateChecker.IsNewerAvailable(current089, "v207.1", 37, out _));
        bool rejected = false;
        try
        {
            MpUpdateChecker.ParseManifest("{\"version\":\"\"}");
        }
        catch (FormatException)
        {
            rejected = true;
        }
        Check("update: empty manifest version is rejected", rejected);
        string path = null;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir != null && path == null; i++, dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "version.json");
            if (File.Exists(candidate))
            {
                path = candidate;
            }
        }
        if (path == null)
        {
            Check("update: version.json exists in the repository", false);
            return;
        }
#if GAME_089
        // корень version.json описывает линию 0.90, у 0.89 своя запись
        var current = MpUpdateChecker.ParseManifestForLine(File.ReadAllText(path), "0.89");
#else
        var current = MpUpdateChecker.ParseManifest(File.ReadAllText(path));
#endif
        Check("update: version.json matches current mod version", current.Version == MpLog.ModVersion);
        Check("update: version.json matches current protocol", current.Protocol == MpLog.Version);
        var line089 = MpUpdateChecker.ParseManifestForLine(File.ReadAllText(path), "0.89");
        Check("update: version.json has the 0.89 line record",
            line089.Version == "v207.3" && line089.Protocol == 37);
    }

    // Р‘РµР»С‹Р№ СЃРїРёСЃРѕРє: РѕР±С‰РёР№ СЃРїРёСЃРѕРє РґРѕРІРµСЂРµРЅРЅС‹С… (РІ РЅР°СЃС‚СЂРѕР№РєР°С…) СЃРєР»Р°РґС‹РІР°РµС‚СЃСЏ СЃРѕ СЃРїРёСЃРєРѕРј РјРёСЂР°; РїРѕ СѓРјРѕР»С‡Р°РЅРёСЋ РІРєР»СЋС‡С‘РЅ.
    // Р”РѕРїСѓСЃРє С…СЂР°РЅРёС‚СЃСЏ С‚РѕР»СЊРєРѕ РІ РјРµС‚Рµ РјРёСЂР°; РѕР±С‰РёР№ СЃРїРёСЃРѕРє РЅР°СЃС‚СЂРѕРµРє Р±РѕР»СЊС€Рµ РЅРµ СѓС‡Р°СЃС‚РІСѓРµС‚.
    private static void TrustedPlayers()
    {
        var settings = MpSettings.Data;
        bool requireWas = settings.RequireTrustedPlayers;
        var trustedWas = settings.TrustedPlayers;
        bool enabledWas = MpMeta.CurrentWhitelist.Enabled;
        var worldEntriesWas = MpMeta.CurrentWhitelist.Entries;
        try
        {
            settings.TrustedPlayers = new List<MpSettings.TrustedPlayer>();
            MpMeta.CurrentWhitelist.Enabled = true;
            MpMeta.CurrentWhitelist.Entries = new List<MpMeta.WhitelistEntry>();
            Check("trusted: РґРѕРїСѓСЃРє РїРѕ СѓРјРѕР»С‡Р°РЅРёСЋ РІРєР»СЋС‡С‘РЅ Сѓ РЅРѕРІРѕРіРѕ РјРёСЂР°", new MpMeta.WhitelistData().Enabled);
            const ulong friend = 76561198000000017UL;
            Check("trusted: РЅРµР·РЅР°РєРѕРјС‹Р№ Р°РєРєР°СѓРЅС‚ РЅРµ РґРѕРІРµСЂРµРЅ РІ РїСѓСЃС‚РѕРј РјРёСЂРµ", !SessionWhitelist.Contains(friend));
            settings.TrustedPlayers.Add(new MpSettings.TrustedPlayer { SteamId = friend, Name = "Friend" });
            Check("trusted: РѕР±С‰РёР№ СЃРїРёСЃРѕРє РЅР°СЃС‚СЂРѕРµРє РЅРµ РІР»РёСЏРµС‚ РЅР° РґРѕСЃС‚СѓРї РІ РјРёСЂРµ", !SessionWhitelist.Contains(friend));
            Check("trusted: Сѓ РґСЂСѓРіРѕРіРѕ РјРёСЂР° СЃРІРѕР№ СЃРїРёСЃРѕРє", new MpMeta.WhitelistData().Entries.Count == 0 && new MpMeta.WhitelistData().Enabled);
            MpMeta.CurrentWhitelist.Entries.Add(new MpMeta.WhitelistEntry { SteamId = friend, Name = "Friend (world)" });
            var snapshot = SessionWhitelist.Snapshot();
            Check("trusted: СЃРїРёСЃРѕРє РјРёСЂР° С‡РёС‚Р°РµС‚СЃСЏ Р±РµР· РґСѓР±Р»РµР№", snapshot.Count == 1 && snapshot.FindAll(e => e.SteamId == friend).Count == 1);
            MpMeta.CurrentWhitelist.Enabled = false;
            Check("trusted: РІС‹РєР»СЋС‡РµРЅРЅС‹Р№ РґРѕРїСѓСЃРє РјРёСЂР° РЅРµ РґРµР№СЃС‚РІСѓРµС‚", !SessionWhitelist.Enabled);
            settings.RequireTrustedPlayers = true;
            Check("trusted: РіР»РѕР±Р°Р»СЊРЅР°СЏ РЅР°СЃС‚СЂРѕР№РєР° Р±РѕР»СЊС€Рµ РЅРµ РІРєР»СЋС‡Р°РµС‚ РґРѕРїСѓСЃРє", !SessionWhitelist.Enabled);
        }
        finally
        {
            settings.RequireTrustedPlayers = requireWas;
            settings.TrustedPlayers = trustedWas;
            MpMeta.CurrentWhitelist.Enabled = enabledWas;
            MpMeta.CurrentWhitelist.Entries = worldEntriesWas;
        }
    }

    private static void NetCopies()
    {
        string folder = Path.Combine(Path.GetTempPath(), "vtmp_netcopy_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var previous = NetCopyMarker.SavesDirectory;
        try
        {
            NetCopyMarker.SavesDirectory = () => folder;
            string stale = "world_net.sav";
            string pendingName = "other_net.sav";
            string backup = "world_net7.sav";
            foreach (string name in new[] { stale, pendingName, backup, "mine.sav" })
            {
                File.WriteAllText(Path.Combine(folder, name), "x");
            }
            File.WriteAllText(Path.Combine(folder, stale + ".mpmeta.json"), "{}");
            NetCopyMarker.Add(stale);
            NetCopyMarker.Add(pendingName);
            NetCopyMarker.Add("mine.sav");
            MultiplayerState.PendingNetSavePath = Path.Combine(folder, pendingName);
            SharedState.Set("VTMP.NetCopySwept", false);
            NetCopyMarker.SweepStale();
            Check("netcopy: a leftover from the list is deleted with its metadata",
                !File.Exists(Path.Combine(folder, stale)) && !File.Exists(Path.Combine(folder, stale + ".mpmeta.json")));
            Check("netcopy: the copy that is about to be loaded is kept", File.Exists(Path.Combine(folder, pendingName)));
            Check("netcopy: a file without the network-copy marker is never deleted", File.Exists(Path.Combine(folder, "mine.sav")));
            Check("netcopy: an exported backup that was never listed is untouched", File.Exists(Path.Combine(folder, backup)));

            NetCopyMarker.Remove(pendingName);
            string markerFile = Path.Combine(folder, "mp_pending_net.txt");
            Check("netcopy: list shrinks after Remove", !File.Exists(markerFile)
                || !File.ReadAllText(markerFile).Contains(pendingName));
        }
        finally
        {
            NetCopyMarker.SavesDirectory = previous;
            MultiplayerState.PendingNetSavePath = null;
            try
            {
                Directory.Delete(folder, true);
            }
            catch (Exception ex)
            {
                // РЅРµ РіР»РѕС‚Р°РµРј РјРѕР»С‡Р°: РѕСЃС‚Р°С‚РѕРє vtmp_netcopy_* РІ %TEMP% РґРѕР»Р¶РµРЅ Р±С‹С‚СЊ РІРёРґРµРЅ РІ РІС‹РІРѕРґРµ С‚РµСЃС‚Р°
                Console.WriteLine("note: temp folder not removed: " + folder + " (" + ex.Message + ")");
            }
        }
    }

    private static void Check(string name, bool passed)
    {
        Console.WriteLine((passed ? "PASS " : "FAIL ") + name);
        if (!passed) _failed++;
    }
}
