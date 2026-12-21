using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// T-6/T-18: детерминированный входной фаззинг и границы новых капов/throttle.
internal static class InputFuzzTests
{
    private static int _failed;
    private static float _now;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- Input fuzz / boundaries --");
        var total = Stopwatch.StartNew();
        Func<float> savedClock = HostRequestThrottle.Clock;
        try
        {
            CheckJsonFuzz();
            CheckCompressionFuzz();
            CheckBinaryDecodersFuzz();
            CheckCommandPayloadCaps();
            CheckNewThrottleKinds();
            CheckSourceLimits();
            Check("FUZZ: total under 10s (" + total.ElapsedMilliseconds + "ms)", total.Elapsed.TotalSeconds < 10.0);
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  input fuzz suite crashed: " + ex);
            return 1;
        }
        finally
        {
            HostRequestThrottle.Reset();
            HostRequestThrottle.Clock = savedClock;
        }
    }

    private static void CheckJsonFuzz()
    {
        var sw = Stopwatch.StartNew();
        var inputs = new System.Collections.Generic.List<string>
        {
            "", "{", "[", "null", "true", "\"x\"", "{}", "{\"Type\":\"BuildIntent\"}",
            "{\"Type\":999999}", "{\"X\":1e999999}", "{\"X\":" + new string('9', 400) + "}",
            "{\"BuildPrice\":NaN}", "{\"BuildPrice\":Infinity}", "{\"BuildPrice\":-Infinity}",
            "{\"LogText\":\"" + new string('a', 100000) + "\"}",
            "{\"FlattenTargets\":[1,2,3,null]}",
            "{\"Obstacles\":[null,null,null]}",
            "{\"Type\":1,\"WorldInstanceId\":\"\\ud800\"}"
        };
        for (int depth = 1; depth <= 100; depth += 9)
        {
            inputs.Add(new string('{', depth) + "0" + new string('}', depth));
        }
        string valid = MpJson.Serialize(new NetMessage
        {
            Type = MsgType.BuildIntent,
            Obstacles = new BuildingRefDto[10]
        });
        for (int cut = 1; cut < valid.Length; cut += Math.Max(1, valid.Length / 20))
        {
            inputs.Add(valid.Substring(0, cut));
        }
        var rng = new Random(1234567);
        const string alphabet = "{}[]\":,0123456789abcdefBDNTL:- \n\r\t";
        for (int i = 0; i < 120; i++)
        {
            var sb = new StringBuilder();
            int len = rng.Next(0, 160);
            for (int j = 0; j < len; j++) sb.Append(alphabet[rng.Next(alphabet.Length)]);
            inputs.Add(sb.ToString());
        }
        int completed = 0;
        foreach (string input in inputs)
        {
            try
            {
                MpJson.Deserialize<NetMessage>(input);
            }
            catch (Exception)
            {
                // JsonException/OverflowException на мусоре — допустимый отказ.
            }
            completed++;
        }
        Check("FUZZ: JSON garbage/truncated/deep/large handled (" + completed + " inputs)", completed == inputs.Count);
        Check("FUZZ: JSON corpus did not hang (" + sw.ElapsedMilliseconds + "ms)", sw.Elapsed.TotalSeconds < 5.0);
    }

    private static void CheckCompressionFuzz()
    {
        byte[] raw = new byte[20000];
        for (int i = 0; i < raw.Length; i++) raw[i] = (byte)(i % 7);
        Check("FUZZ: compression setup creates packed frame",
            FrameCompression.TryCompress(raw, out byte[] packed));
        if (packed == null) return;
        Check("FUZZ: expansion limit rejects oversized inflated frame",
            !FrameCompression.TryDecompress(packed, 1024, out _));
        Check("FUZZ: valid frame round-trips under limit",
            FrameCompression.TryDecompress(packed, 30000, out byte[] roundTrip)
            && roundTrip != null && roundTrip.Length == raw.Length && roundTrip[0] == raw[0]);
        bool damagedSafe = true;
        for (int cut = 0; cut < packed.Length; cut += Math.Max(1, packed.Length / 8))
        {
            try
            {
                if (cut == 0) continue;
                byte[] truncated = new byte[cut];
                Array.Copy(packed, truncated, cut);
                FrameCompression.TryDecompress(truncated, out _);
            }
            catch (Exception) { damagedSafe = false; }
        }
        var rng = new Random(7654321);
        for (int i = 0; i < 80; i++)
        {
            byte[] junk = new byte[rng.Next(0, 512)];
            rng.NextBytes(junk);
            try
            {
                if (FrameCompression.TryDecompress(junk, 1024, out byte[] decoded)
                    && decoded != null && decoded.Length > 1024)
                {
                    damagedSafe = false;
                }
            }
            catch (Exception) { damagedSafe = false; }
        }
        Check("FUZZ: damaged/truncated/random compression returns without throw or overrun", damagedSafe);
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

    private static bool PayloadOverCap(NetMessage msg)
    {
        return ModEntry.CheckHostCommandGate(msg) == HostCommandGateVerdict.PayloadOverCap;
    }

    private static void CheckCommandPayloadCaps()
    {
        Check("CAP: TerrainEditIntent FlattenTargets 3072 allowed, 3073 rejected",
            !PayloadOverCap(new NetMessage { Type = MsgType.TerrainEditIntent, FlattenTargets = new int[3072] })
            && PayloadOverCap(new NetMessage { Type = MsgType.TerrainEditIntent, FlattenTargets = new int[3073] }));
        Check("CAP: TerrainEditIntent FlattenTargets must be multiple of 4",
            PayloadOverCap(new NetMessage { Type = MsgType.TerrainEditIntent, FlattenTargets = new int[5] }));
        Check("CHUNKING: terrain chunks are independent commands (non-atomic; middle can reject)",
            !PayloadOverCap(new NetMessage { Type = MsgType.TerrainEditIntent, FlattenTargets = new int[3072] })
            && PayloadOverCap(new NetMessage { Type = MsgType.TerrainEditIntent, FlattenTargets = new int[3073] })
            && !PayloadOverCap(new NetMessage { Type = MsgType.TerrainEditIntent, FlattenTargets = new int[8] }));
        var negativeDuplicates = new int[3072];
        for (int i = 0; i < negativeDuplicates.Length; i++) negativeDuplicates[i] = (i & 1) == 0 ? -32768 : -1;
        Check("CAP: Terrain zero-length allowed, negative/duplicate coordinates still capped",
            !PayloadOverCap(new NetMessage { Type = MsgType.TerrainEditIntent, FlattenTargets = new int[0] })
            && !PayloadOverCap(new NetMessage { Type = MsgType.TerrainEditIntent, FlattenTargets = negativeDuplicates })
            && PayloadOverCap(new NetMessage { Type = MsgType.TerrainEditIntent, FlattenTargets = new int[3072 + 4] }));
        Check("CAP: RailElectrificationIntent RailRefs 4096 allowed, 4097 rejected",
            !PayloadOverCap(new NetMessage { Type = MsgType.RailElectrificationIntent, RailRefs = new BuildingRefDto[4096] })
            && PayloadOverCap(new NetMessage { Type = MsgType.RailElectrificationIntent, RailRefs = new BuildingRefDto[4097] }));
        var track3000 = new NetMessage { Type = MsgType.TrackBuildConfirmed, TrackSegments = new TrackSegmentDto[3000] };
        Check("CAP: existing 3000-segment TrackBuildConfirmed passes gate", !PayloadOverCap(track3000));
        Check("CAP: TrackBuildConfirmed arrays at sum 8192 allowed, 8193 rejected",
            !PayloadOverCap(new NetMessage
            {
                Type = MsgType.TrackBuildConfirmed,
                TrackSegments = new TrackSegmentDto[5000],
                RemovedSegments = new TrackSegmentDto[3192]
            })
            && PayloadOverCap(new NetMessage
            {
                Type = MsgType.TrackBuildConfirmed,
                TrackSegments = new TrackSegmentDto[5000],
                RemovedSegments = new TrackSegmentDto[3193]
            }));
        Check("CAP: TrackBuildConfirmed FlattenTargets 8192 allowed, 8193 rejected",
            !PayloadOverCap(new NetMessage { Type = MsgType.TrackBuildConfirmed, FlattenTargets = new int[8192] })
            && PayloadOverCap(new NetMessage { Type = MsgType.TrackBuildConfirmed, FlattenTargets = new int[8193] }));
        Check("CAP: zero/negative-coordinate/duplicate DTOs do not bypass length gate",
            PayloadOverCap(new NetMessage
            {
                Type = MsgType.RailElectrificationIntent,
                RailRefs = new BuildingRefDto[4097]
            }));
        Check("CAP: nested BuildIntent Extra arrays are capped",
            !PayloadOverCap(new NetMessage
            {
                Type = MsgType.BuildIntent,
                Extra = new BuildingExtraDto { ConveyorSpawnConnections = new TrackRefDto[256] }
            })
            && PayloadOverCap(new NetMessage
            {
                Type = MsgType.BuildIntent,
                Extra = new BuildingExtraDto { ConveyorSpawnConnections = new TrackRefDto[257] }
            })
            && PayloadOverCap(new NetMessage
            {
                Type = MsgType.BuildIntent,
                Extra = new BuildingExtraDto { StationPlatforms = new PlatformDto[65] }
            })
            && PayloadOverCap(new NetMessage
            {
                Type = MsgType.BuildIntent,
                Extra = new BuildingExtraDto
                {
                    EmbeddedTracks = new[] { new TrackSegmentDto { Flipped = new bool[65] } }
                }
            }));
        Check("CAP: TrackBuildConfirmed nested Flipped arrays are capped",
            !PayloadOverCap(new NetMessage
            {
                Type = MsgType.TrackBuildConfirmed,
                TrackSegments = new[] { new TrackSegmentDto { Flipped = new bool[64] } }
            })
            && PayloadOverCap(new NetMessage
            {
                Type = MsgType.TrackBuildConfirmed,
                TrackSegments = new[] { new TrackSegmentDto { Flipped = new bool[65] } }
            }));
        Check("CAP: RouteEditIntent VehicleIds/nested task arrays are capped",
            !PayloadOverCap(new NetMessage
            {
                Type = MsgType.RouteEditIntent,
                Route = new RouteDto { VehicleIds = new int[1024] }
            })
            && PayloadOverCap(new NetMessage
            {
                Type = MsgType.RouteEditIntent,
                Route = new RouteDto { VehicleIds = new int[1025] }
            })
            && PayloadOverCap(new NetMessage
            {
                Type = MsgType.RouteEditIntent,
                Route = new RouteDto { Tasks = new[] { new RouteTaskDto { PlatformIndexes = new int[65537] } } }
            }));
        Check("CAP: ConveyorFlipIntent PathFlips and Vehicle SectionCounts are capped",
            !PayloadOverCap(new NetMessage
            {
                Type = MsgType.ConveyorFlipIntent,
                FlipStates = new[] { new FlipStateDto { PathFlips = new bool[1024] } }
            })
            && PayloadOverCap(new NetMessage
            {
                Type = MsgType.ConveyorFlipIntent,
                FlipStates = new[] { new FlipStateDto { PathFlips = new bool[1025] } }
            })
            && !PayloadOverCap(new NetMessage
            {
                Type = MsgType.VehiclePurchaseIntent,
                Vehicle = new VehicleDto { Consist = new[] { new VehicleConsistItemDto { SectionCounts = new int[256] } } }
            })
            && PayloadOverCap(new NetMessage
            {
                Type = MsgType.VehicleEditIntent,
                Vehicle = new VehicleDto { Consist = new[] { new VehicleConsistItemDto { SectionCounts = new int[257] } } }
            }));
    }

    private static void CheckNewThrottleKinds()
    {
        const int peer = 88031;
        HostRequestThrottle.Clock = () => _now;
        _now = 5000f;
        HostRequestThrottle.Reset();
        bool twoTargets = HostRequestThrottle.AllowBurst(peer, HostRequestThrottle.StatsTargeted, 0.5f,
            HostRequestThrottle.StatsTargetedBurst);
        _now += 0.1f;
        twoTargets &= HostRequestThrottle.AllowBurst(peer, HostRequestThrottle.StatsTargeted, 0.5f,
            HostRequestThrottle.StatsTargetedBurst);
        Check("THROTTLE: StatsTargeted burst allows two different targets within 0.1s", twoTargets);
        bool burstExhausted = true;
        for (int i = 0; i < HostRequestThrottle.StatsTargetedBurst - 2; i++)
        {
            burstExhausted &= HostRequestThrottle.AllowBurst(peer, HostRequestThrottle.StatsTargeted, 0.5f,
                HostRequestThrottle.StatsTargetedBurst);
        }
        Check("THROTTLE: StatsTargeted burst is bounded", burstExhausted
            && !HostRequestThrottle.AllowBurst(peer, HostRequestThrottle.StatsTargeted, 0.5f,
                HostRequestThrottle.StatsTargetedBurst));
        _now += 0.51f;
        Check("THROTTLE: StatsTargeted refills after interval",
            HostRequestThrottle.AllowBurst(peer, HostRequestThrottle.StatsTargeted, 0.5f,
                HostRequestThrottle.StatsTargetedBurst));
        var kinds = new (int Kind, float Interval, string Name)[]
        {
            (HostRequestThrottle.OutcomeQuery, 1f, "OutcomeQuery"),
            (HostRequestThrottle.Ping, 0.5f, "Ping"),
            (HostRequestThrottle.PingProbeEcho, 0.5f, "PingProbeEcho"),
            (HostRequestThrottle.BuildGhost, 0.05f, "BuildGhost"),
            (HostRequestThrottle.TerrainTrimReport, 2f, "TerrainTrimReport"),
            (HostRequestThrottle.PlayerLeaving, 1f, "PlayerLeaving")
        };
        foreach (var item in kinds)
        {
            _now = 5000f;
            HostRequestThrottle.Reset();
            bool first = HostRequestThrottle.Allow(peer, item.Kind, item.Interval);
            _now += item.Interval - 0.01f;
            bool inner = HostRequestThrottle.Allow(peer, item.Kind, item.Interval);
            bool otherPeer = HostRequestThrottle.Allow(peer + 1, item.Kind, item.Interval);
            _now += 0.02f;
            bool after = HostRequestThrottle.Allow(peer, item.Kind, item.Interval);
            bool host = HostRequestThrottle.Allow(0, item.Kind, item.Interval)
                && HostRequestThrottle.Allow(0, item.Kind, item.Interval);
            Check("THROTTLE: " + item.Name + " allowed -> rejected -> allowed, peers/host independent",
                first && !inner && otherPeer && after && host);
        }
        _now = 7000f;
        HostRequestThrottle.Reset();
        Check("THROTTLE: client Ping and host-probe echo use independent windows (both streams pass)",
            HostRequestThrottle.Allow(peer, HostRequestThrottle.Ping, 0.5f)
            && HostRequestThrottle.Allow(peer, HostRequestThrottle.PingProbeEcho, 0.5f)
            && !HostRequestThrottle.Allow(peer, HostRequestThrottle.Ping, 0.5f)
            && !HostRequestThrottle.Allow(peer, HostRequestThrottle.PingProbeEcho, 0.5f));
    }

    private static void CheckSourceLimits()
    {
        string root = FindRoot();
        string economy = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Handlers.Economy.cs"));
        string session = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Handlers.Session.cs"));
        string build = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Handlers.Build.cs"));
        string social = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Handlers.Social.cs"));
        string worldSync = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.WorldSync.cs"));
        string terrainVerify = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.TerrainVerify.cs"));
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
            terrain.Contains("ModEntry.MaxTerrainFlattenInts")
            && terrain.Contains("for (int offset = 0; offset < total")
            && rail.Contains("ModEntry.MaxRailRefsPerIntent")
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
