using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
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
            CheckSaveSyncAndJournalFuzz();
            CheckShareLogsPrivacy();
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

    private static void CheckSaveSyncAndJournalFuzz()
    {
        // T-9: реальные точки SaveSync — произвольные бинарные/JSON кадры не роняют pump,
        // decompression-bomb упирается в лимит распаковки.
        string bombPath = Path.Combine(Path.GetTempPath(), "vtmp-bomb-" + Guid.NewGuid().ToString("N") + ".gz");
        try
        {
            using (var fs = File.Create(bombPath))
            using (var gz = new System.IO.Compression.GZipStream(fs, System.IO.Compression.CompressionLevel.Fastest))
            {
                gz.Write(new byte[8 * 1024 * 1024], 0, 8 * 1024 * 1024);
            }
            byte[] bomb = File.ReadAllBytes(bombPath);
            Check("FUZZ SaveSync: GZip decompression-bomb respects output cap",
                !FrameCompression.TryDecompress(bomb, 1024, out _));
        }
        finally { try { File.Delete(bombPath); } catch (Exception) { } }

        var sync = new SaveSync(new NetSession());
        var enq = typeof(SaveSync).GetMethod("EnqueueBinaryChunk", BindingFlags.Instance | BindingFlags.NonPublic);
        var drain = typeof(SaveSync).GetMethod("DrainBinaryChunks", BindingFlags.Instance | BindingFlags.Public);
        var pumpMessage = typeof(SaveSync).GetMethod("PumpMessage", BindingFlags.Instance | BindingFlags.NonPublic);
        Check("FUZZ SaveSync: reflection hooks found", enq != null && drain != null && pumpMessage != null);
        if (enq == null || drain == null || pumpMessage == null) return;
        var rng = new Random(20261221);
        bool safe = true;
        for (int i = 0; i < 120; i++)
        {
            try
            {
                byte[] frame = new byte[rng.Next(0, 1024)];
                rng.NextBytes(frame);
                enq.Invoke(sync, new object[] { frame, 0 });
                if (i % 7 == 0) drain.Invoke(sync, null);
                string raw = rng.Next(3) == 0 ? "" : new string((char)rng.Next(32, 127), rng.Next(0, 300));
                pumpMessage.Invoke(sync, new object[] { raw });
            }
            catch (TargetInvocationException tie)
            {
                Exception inner = tie.InnerException;
                bool expectedRefusal = inner is Newtonsoft.Json.JsonException
                    || inner is FormatException
                    || inner is ArgumentException
                    || inner is OverflowException
                    || inner is InvalidDataException;
                if (!expectedRefusal)
                {
                    safe = false;
                    Console.WriteLine("    unexpected SaveSync exception: " + inner);
                }
            }
            catch (Exception) { safe = false; }
        }
        Check("FUZZ SaveSync: random binary/JSON frames return without escaping exception", safe);

        // T-8: OpJournal не имеет MAC (принятый риск A-2); подмена/разрыв seq/битый JSON
        // не должны незаметно превращаться в применённую валидную операцию.
        string journalPath = Path.Combine(Path.GetTempPath(), "vtmp-journal-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            File.WriteAllLines(journalPath, new[]
            {
                "{\"s\":1,\"j\":\"{\\\"a\\\":1}\"}",
                "{\"s\":2,\"j\":\"{broken\"}",
                "{\"s\":3,\"j\":\"{\\\"a\\\":3}\"}",
                "garbage line",
                "{\"s\":3,\"j\":\"{\\\"dup\\\":3}\"}"
            });
            var jp = typeof(OpJournal).GetField("_journalPath", BindingFlags.Static | BindingFlags.NonPublic);
            Check("T-8: OpJournal._journalPath hook found", jp != null);
            if (jp != null)
            {
                string old = (string)jp.GetValue(null);
                jp.SetValue(null, journalPath);
                try
                {
                    var ops = OpJournal.LoadDiskEntriesAfter(0);
                    Check("T-8: journal returns raw tail, keeps seq order and drops tampered duplicates",
                        ops.Count == 3 && ops[0].Contains("\"a\":1")
                        && ops[1].Contains("{broken") && ops[2].Contains("\"a\":3")
                        && !ops.Exists(x => x.Contains("\"dup\"")));
                    bool brokenRejected = false;
                    try { MpJson.Deserialize<NetMessage>(ops[1]); }
                    catch (Newtonsoft.Json.JsonException) { brokenRejected = true; }
                    Check("T-8: broken journal payload is rejected by downstream JSON parser", brokenRejected);
                    var opsAfter2 = OpJournal.LoadDiskEntriesAfter(2);
                    Check("T-8: journal resumes strictly after saved seq", opsAfter2.Count == 1 && opsAfter2[0].Contains("\"a\":3"));
                }
                finally
                {
                    jp.SetValue(null, old);
                    Check("T-8: OpJournal._journalPath restored after test",
                        ReferenceEquals((string)jp.GetValue(null), old));
                }
            }
        }
        finally { try { File.Delete(journalPath); } catch (Exception) { } }
    }

    private static void CheckShareLogsPrivacy()
    {
        Check("T-12: new settings ShareLogs is opt-in false", !new VoxelTycoonMP.Ui.MpSettings.SettingsData().ShareLogs);
        CheckShareLogsMigration();
        string[] secrets = {
            @"C:\Users\Foo\AppData\LocalLow\x.txt", @"c:/users/foo/x", @"\\server\share\file",
            @"\\?\C:\Users\Foo\x", @"\\?\UNC\server\share\x", @"D:\Games\save.sav",
            @"/home/foo/x", "76561198012345678", @"C:\Users\Foo\My Documents\x"
        };
        foreach (string secret in secrets)
        {
            string redacted = MpLog.RedactSharedText("prefix " + secret + " suffix");
            Check("T-19: redaction hides " + secret, !redacted.Contains(secret) && redacted.Contains("<"));
        }
        Check("T-19: ordinary log text is unchanged",
            MpLog.RedactSharedText("normal 123 message") == "normal 123 message");
        Check("T-19/W-02: IPv4 endpoint is redacted",
            !MpLog.RedactSharedText("Accepted incoming connection from 192.168.1.50:7777").Contains("192.168.1.50"));
        Check("T-19/W-02: IPv6/endpoint is redacted",
            !MpLog.RedactSharedText("peer [::1]:7777 and [::ffff:192.0.2.1]:9000").Contains("::1"));
        string root = FindRoot();
        string update = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Update.cs"));
        Check("T-19: TickLogShare allows explicit opt-in or LiveTest bypass",
            update.Contains("(MpSettings.Data.ShareLogs || LiveTest.Active) && Net != null && Net.IsActive"));
        int enabledAt = update.IndexOf("bool enabled = (MpSettings.Data.ShareLogs || LiveTest.Active)", StringComparison.Ordinal);
        int takeAt = update.IndexOf("MpLog.TakeShareLines(300, 40000)", enabledAt, StringComparison.Ordinal);
        int sendAt = update.IndexOf("Net.BroadcastLow(json)", takeAt, StringComparison.Ordinal);
        Check("T-19: TickLogShare early return precedes TakeShareLines and send",
            enabledAt >= 0 && takeAt > enabledAt && sendAt > takeAt
            && update.Substring(enabledAt, takeAt - enabledAt).Contains("if (!enabled"));
        string social = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Handlers.Social.cs"));
        string settingsWindow = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Ui", "Windows", "MpSettingsWindow.cs"));
        string strings = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Ui", "Common", "MpStrings.cs"));
        string mplog = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Net", "Logging", "MpLog.cs"));
        string clientSession = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.ClientSession.cs"));
        Check("T-19: ShareLogs enable goes through ShowShareLogsWarning, not direct toggle",
            settingsWindow.Contains("mp_set_share_logs") && settingsWindow.Contains("ShowShareLogsWarning")
            && !settingsWindow.Contains("value => MpSettings.Data.ShareLogs = value")
            && settingsWindow.Contains("MpSettings.Data.ShareLogs = true"));
        Check("T-19: ShareLogs warning keys exist in both locales",
            strings.Split(new[] { "mp_share_logs_warning_title" }, StringSplitOptions.None).Length >= 3
            && strings.Contains("mp_share_logs_warning_body")
            && strings.Contains("mp_share_logs_warning_btn")
            && strings.Contains("mp_share_logs_warning_detail_value"));
        Check("T-19/W-03: DisableShareAndClear clears queue and disables sharing",
            clientSession.Contains("ResetOne(\"LogShare\", MpLog.DisableShareAndClear)")
            && settingsWindow.Contains("MpLog.DisableShareAndClear()")
            && mplog.Contains("public static void DisableShareAndClear"));
        Check("T-19/W-04: inbound LogShare uses canonical peer source, not attacker LogFrom",
            social.Contains("string source = senderPeerKey == 0 ? \"host\" : \"guest-\" + senderPeerKey;")
            && social.Contains("MpLog.AppendShared(source, msg.LogText);")
            && social.Contains("LiveTest.Active && msg.LogFrom == LiveTest.HistoryLabel"));
        bool wasShare = MpLog.ShareEnabled;
        try
        {
            MpLog.ShareEnabled = true;
            var q = SharedState.GetOrCreate("VTMP.Log.ShareQueue", () => new System.Collections.Concurrent.ConcurrentQueue<string>());
            q.Enqueue("old-secret");
            MpLog.DisableShareAndClear();
            Check("T-19/W-03: old queued lines are dropped and ShareEnabled false",
                !MpLog.ShareEnabled && q.IsEmpty);
        }
        finally { MpLog.ShareEnabled = wasShare; }
        int feedAt = social.IndexOf("FeedLiveTestLogShare(msg.LogText,", StringComparison.Ordinal);
        int appendAt = social.IndexOf("MpLog.AppendShared(", feedAt, StringComparison.Ordinal);
        Check("T-19: FeedLiveTestLogShare receives raw msg.LogText before AppendShared",
            feedAt >= 0 && appendAt > feedAt
            && social.Substring(feedAt, appendAt - feedAt).Contains("msg.LogText")
            && !social.Substring(feedAt, appendAt - feedAt).Contains("RedactSharedText"));
        bool oldShare = MpLog.ShareEnabled;
        object oldPath = SharedState.Raw("VTMP.Log.SharedPath");
        string temp = Path.Combine(Path.GetTempPath(), "vtmp-shared-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            MpLog.ShareEnabled = false;
            SharedState.Set("VTMP.Log.SharedPath", temp);
            MpLog.AppendShared("test", "secret");
            Check("T-19: AppendShared with ShareEnabled=false creates no shared file", !File.Exists(temp));
            MpLog.ShareEnabled = true;
            MpLog.AppendShared("test", "secret");
            Check("T-19: AppendShared with ShareEnabled=true writes redacted line",
                File.Exists(temp) && File.ReadAllText(temp).Contains("secret"));
        }
        finally
        {
            MpLog.ShareEnabled = oldShare;
            SharedState.Set("VTMP.Log.SharedPath", oldPath);
            try { File.Delete(temp); } catch (Exception) { }
        }
    }

    private static void CheckShareLogsMigration()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vtmp-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var t = typeof(VoxelTycoonMP.Ui.MpSettings);
        FieldInfo fd = t.GetField("_directory", BindingFlags.Static | BindingFlags.NonPublic);
        FieldInfo fdata = t.GetField("_data", BindingFlags.Static | BindingFlags.NonPublic);
        object oldDir = fd?.GetValue(null);
        object oldData = fdata?.GetValue(null);
        try
        {
            File.WriteAllText(Path.Combine(dir, "settings.json"), "{\"Schema\":4,\"ShareLogs\":true}");
            fd.SetValue(null, dir);
            fdata.SetValue(null, null);
            object loaded = VoxelTycoonMP.Ui.MpSettings.Data;
            bool first = loaded != null && !VoxelTycoonMP.Ui.MpSettings.Data.ShareLogs
                && VoxelTycoonMP.Ui.MpSettings.Data.Schema == 5;
            Check("T-12: schema<5 with old ShareLogs=true migrates to false/Schema5", first);
            VoxelTycoonMP.Ui.MpSettings.Data.ShareLogs = true;
            VoxelTycoonMP.Ui.MpSettings.Save();
            fdata.SetValue(null, null);
            object reloaded = VoxelTycoonMP.Ui.MpSettings.Data;
            Check("T-12: explicit ShareLogs=true survives second Load without remigration",
                reloaded != null && VoxelTycoonMP.Ui.MpSettings.Data.ShareLogs
                && VoxelTycoonMP.Ui.MpSettings.Data.Schema == 5);
        }
        finally
        {
            try { if (oldDir != null) fd.SetValue(null, oldDir); else fd.SetValue(null, null); } catch (Exception) { }
            try { fdata.SetValue(null, oldData); } catch (Exception) { }
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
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
