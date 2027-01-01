using System;
using System.IO;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Проверки, которым не нужны файлы игры: их же собирает hosttest и запускает GitHub.
internal static partial class InputFuzzTests
{
    /// <summary>Только проверки этого файла; полный набор — Run().</summary>
    public static int RunWithoutGame()
    {
        _failed = 0;
        CheckBinaryDecodersFuzz();
        CheckSourceLimits();
        return _failed;
    }

    private static int _failed;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    private static void CheckBinaryDecodersFuzz()
    {
        var rng = new Random(998877);
        bool safe = true;
        for (int i = 0; i < 160; i++)
        {
            byte[] junk = new byte[rng.Next(0, 512)];
            rng.NextBytes(junk);
            try
            {
                CargoBatchBinary.TryUnpack(junk, out _, out _);
                PositionBinary.TryUnpack(junk, "fuzz-world", out _, out _, out _, out _);
                PositionBinary.TryPeekWorldHash(junk, out _);
            }
            catch (Exception) { safe = false; }
        }
        try
        {
            CargoBatchBinary.TryUnpack(null, out _, out _);
            PositionBinary.TryUnpack(null, "fuzz-world", out _, out _, out _, out _);
            PositionBinary.TryPeekWorldHash(null, out _);
        }
        catch (Exception) { safe = false; }
        Check("FUZZ: CargoBatchBinary/PositionBinary reject random/null without throw", safe);
    }

    private static void CheckSourceLimits()
    {
        string root = FindRoot();
        string economy = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Economy", "EconomyMessages.cs"));
        string session = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Core", "Session", "SessionMessages.cs"));
        string build = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "World", "WorldMessages.cs"));
        string social = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Core", "Session", "SocialMessages.cs"));
        string worldSync = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "World", "WorldSync", "WorldSyncHost.cs"));
        string terrainVerify = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "World", "TerrainVerifyMessages.cs"));
        string ping = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Ui", "Social", "PingSync.cs"));
        string chat = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Ui", "Social", "ChatLog.cs"));
        string rename = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "World", "RenameSync.cs"));
        string terrain = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "World", "TerrainSync.cs"));
        string rail = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Patches", "Build", "Rail_SetElectrificationMode_Patch.cs"));
        Check("LIMITS: StatsTargeted throttle present", economy.Contains("HostRequestThrottle.StatsTargeted"));
        Check("LIMITS: StatsTargeted uses burst token bucket, not hard interval",
            economy.Contains("HostRequestThrottle.AllowBurst(senderPeerKey, HostRequestThrottle.StatsTargeted")
            && economy.Contains("HostRequestThrottle.StatsTargetedBurst"));
        Check("LIMITS: StateHeal length/group caps present before Split",
            InOrder(economy, "MaxStateHealGroupsLength", "MaxStateHealGroupsCount", ".Split(',')"));
        Check("LIMITS: OutcomeQuery throttle present", session.Contains("HostRequestThrottle.OutcomeQuery"));
        Check("LIMITS: Ping throttle and echo cap present",
            session.Contains("HostRequestThrottle.Ping") && ping.Contains("MaxPingEchoJsonLength"));
        Check("LIMITS: Ping client and host-probe echo use different kinds",
            session.Contains("msg.CursorSeq < 0 ? HostRequestThrottle.PingProbeEcho : HostRequestThrottle.Ping"));
        Check("LIMITS: the end of a building preview is counted apart from its updates",
            build.Contains("msg.GhostValid ? HostRequestThrottle.BuildGhost : HostRequestThrottle.BuildGhostEnd, 0.05f"));
        Check("LIMITS: BuildGhost throttle and raw JSON cap present",
            build.Contains("HostRequestThrottle.BuildGhost") && build.Contains("rawGhostJson.Length > MaxGhostJsonLength"));
        Check("LIMITS: TerrainTrimFailed throttle present", terrainVerify.Contains("HostRequestThrottle.TerrainTrimReport"));
        Check("LIMITS: PlayerLeaving throttle present", session.Contains("HostRequestThrottle.PlayerLeaving"));
        Check("LIMITS: LogText cap checked before FeedLiveTestLogShare",
            social.Contains("MaxLogTextLength") && InOrder(social, "MaxLogTextLength", "FeedLiveTestLogShare"));
        Check("LIMITS: ZoneKeys rejects before loop", worldSync.Contains("msg.ZoneKeys.Length > MaxZonesPerRequest"));
        Check("LIMITS: Chat raw cap before Sanitize",
            chat.Contains("MaxRawInputLength") && InOrder(chat, "MaxRawInputLength", "MpUi.Sanitize(msg.ChatText"));
        Check("LIMITS: Rename raw cap rejects with rename_too_long",
            rename.Contains("MaxRawNameLength") && rename.Contains("MpOpContext.Reject(\"rename_too_long\")"));
        Check("LIMITS: client terrain/rail commands are chunked under server caps",
            terrain.Contains("CommandPayloadLimits.MaxTerrainFlattenInts")
            && terrain.Contains("for (int offset = 0; offset < total")
            && rail.Contains("CommandPayloadLimits.MaxRailRefsPerIntent")
            && rail.Contains("for (int offset = 0; offset < refs.Length"));
    }

    private static bool InOrder(string body, params string[] needles)
    {
        int at = 0;
        foreach (string needle in needles)
        {
            int found = body.IndexOf(needle, at, StringComparison.Ordinal);
            if (found < 0) return false;
            at = found + needle.Length;
        }
        return true;
    }

    private static string FindRoot()
    {
        string folder = AppContext.BaseDirectory;
        while (folder != null)
        {
            if (File.Exists(Path.Combine(folder, "tools", "verify_all.cmd"))) return folder;
            folder = Directory.GetParent(folder)?.FullName;
        }
        throw new InvalidOperationException("repo root not found");
    }
}
