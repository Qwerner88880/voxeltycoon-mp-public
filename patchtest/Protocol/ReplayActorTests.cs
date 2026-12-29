using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace PatchTest;

// VT205-05 / VT205-14: краш-реплей берёт актора/компанию только из доверенного
// заголовка журнальной записи (а не из клиентского CompanyId/ContractActorGuid/
// Vehicle.CompanyId/JoinNonce), а наука рецепта в реплее спрашивается у актора.
internal static class ReplayActorTests
{
    private static int _failed;

    private const string MainGuid = "11111111111111111111111111111111";
    private const string ActorGuid = "22222222222222222222222222222222";
    private const string VictimGuid = "33333333333333333333333333333333";

    private static readonly BindingFlags StaticPrivate = BindingFlags.Static | BindingFlags.NonPublic;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- replay actor context / research fallback --");
        try
        {
            SeedCompanies();
            CheckJournalHeaderRoundTrip();
            CheckReplayActorCompany();
            CheckResearchUsesReplayActor();
            CheckLegacyJournalFailClosed();
            CheckSourceGuards();
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  replay actor suite crashed: " + ex);
            return 1;
        }
        finally
        {
            ModEntry.ReplayingJournal = false;
            MpOpContext.EndOp();
            HostPeerRegistry.Clear();
            CompanyRegistry.LoadFrom(new List<CompanyRecord>(), new List<PlayerBinding>(), "coop");
            CompanyResearch.Clear();
        }
    }

    private static void SeedCompanies()
    {
        CompanyRegistry.LoadFrom(new List<CompanyRecord>
        {
            new CompanyRecord { Guid = MainGuid, CompanyId = 1, Name = "Main", IsMain = true },
            new CompanyRecord { Guid = ActorGuid, CompanyId = 2, Name = "Actor" },
            new CompanyRecord { Guid = VictimGuid, CompanyId = 3, Name = "Victim" }
        }, new List<PlayerBinding>(), "separate");
    }

    private static OpJournal.ReplayEntry TrustedEntry(bool hostLocal = false)
    {
        return new OpJournal.ReplayEntry
        {
            Seq = 12,
            Json = "{}",
            HasHeader = true,
            ActorPlayerId = hostLocal ? 0 : 7,
            ActorCompanyGuid = hostLocal ? MainGuid : ActorGuid,
            Nonce = hostLocal ? "" : "host-canonical-nonce",
            HostLocal = hostLocal
        };
    }

    private static void CheckJournalHeaderRoundTrip()
    {
        string journalPath = Path.Combine(Path.GetTempPath(), "vtmp-replay-actor-" + Guid.NewGuid().ToString("N") + ".log");
        FieldInfo runningField = typeof(OpJournal).GetField("_running", StaticPrivate);
        FieldInfo pathField = typeof(OpJournal).GetField("_journalPath", StaticPrivate);
        FieldInfo committedField = typeof(OpJournal).GetField("_committed", StaticPrivate);
        FieldInfo retainedField = typeof(OpJournal).GetField("_retainedChars", StaticPrivate);
        FieldInfo flushedField = typeof(OpJournal).GetField("_flushedThroughSeq", StaticPrivate);
        FieldInfo pendingField = typeof(OpJournal).GetField("_pendingTruncateSeq", StaticPrivate);
        FieldInfo generationField = typeof(OpJournal).GetField("_writerGeneration", StaticPrivate);
        MethodInfo flushMethod = typeof(OpJournal).GetMethod("FlushToDisk", StaticPrivate);
        Check("REPLAY: OpJournal hooks found", runningField != null && pathField != null && committedField != null
            && retainedField != null && flushedField != null && pendingField != null && generationField != null
            && flushMethod != null);
        if (runningField == null || pathField == null || committedField == null || retainedField == null
            || flushedField == null || pendingField == null || generationField == null || flushMethod == null)
        {
            return;
        }
        int oldRunning = (int)runningField.GetValue(null);
        string oldPath = (string)pathField.GetValue(null);
        long oldRetained = (long)retainedField.GetValue(null);
        long oldFlushed = (long)flushedField.GetValue(null);
        long oldPending = (long)pendingField.GetValue(null);
        var committed = (IList)committedField.GetValue(null);
        var oldEntries = new ArrayList();
        foreach (object entry in committed)
        {
            oldEntries.Add(entry);
        }
        try
        {
            committed.Clear();
            retainedField.SetValue(null, 0L);
            flushedField.SetValue(null, 0L);
            pendingField.SetValue(null, 0L);
            pathField.SetValue(null, journalPath);
            runningField.SetValue(null, 1);

            // Живая операция: заголовок должен прийти из HostPeerRegistry (канонический nonce
            // и компания пира), а не из полей сообщения.
            HostPeerRegistry.Open(500, "Tester", "canonical-live-nonce");
            HostPeerRegistry.Find(500).CompanyGuid = ActorGuid;
            ModEntry.ReplayingJournal = false;
            MpOpContext.BeginOp(77, 500, 42, "canonical-live-nonce", 0);
            OpJournal.Append(20, "{\"live\":1}");
            MpOpContext.EndOp();
            HostPeerRegistry.Clear();

            // Хост-локальная запись (CurrentOpSeq==0) получает HostLocal и компанию хоста.
            OpJournal.Append(21, "{\"host\":2}", new MpOpContext.JournalActor(0, MainGuid, "", true));

            int generation = (int)generationField.GetValue(null);
            flushMethod.Invoke(null, new object[] { generation });
            var entries = OpJournal.LoadDiskReplayEntriesAfter(0);
            Check("REPLAY: journal file round-trips two entries", entries.Count == 2);
            if (entries.Count == 2)
            {
                var live = entries[0];
                Check("REPLAY: live entry header uses trusted peer company/player/canonical nonce",
                    live.Seq == 20 && live.HasHeader && live.ActorPlayerId == 42
                    && live.ActorCompanyGuid == ActorGuid && live.Nonce == "canonical-live-nonce"
                    && !live.HostLocal && live.Json == "{\"live\":1}");
                var host = entries[1];
                Check("REPLAY: host-local entry header carries host local marker/company",
                    host.Seq == 21 && host.HasHeader && host.ActorPlayerId == 0
                    && host.ActorCompanyGuid == MainGuid && host.Nonce == "" && host.HostLocal
                    && host.Json == "{\"host\":2}");
            }
            var raw = OpJournal.LoadDiskEntriesAfter(0);
            Check("REPLAY: legacy LoadDiskEntriesAfter still returns raw JSON tail",
                raw.Count == 2 && raw[0] == "{\"live\":1}" && raw[1] == "{\"host\":2}");
            var tail = OpJournal.LoadDiskReplayEntriesAfter(20);
            Check("REPLAY: header-aware loader resumes strictly after saved seq",
                tail.Count == 1 && tail[0].Seq == 21 && tail[0].HostLocal);
            string text = File.Exists(journalPath) ? File.ReadAllText(journalPath, Encoding.UTF8) : "";
            Check("REPLAY: on-disk line contains actor/header fields before j",
                text.Contains("\"s\":20,\"a\":42,\"c\":\"") && text.Contains("\"n\":\"canonical-live-nonce\"")
                && text.Contains("\"h\":0,\"j\":\""));
        }
        finally
        {
            committed.Clear();
            foreach (object entry in oldEntries)
            {
                committed.Add(entry);
            }
            runningField.SetValue(null, oldRunning);
            pathField.SetValue(null, oldPath);
            retainedField.SetValue(null, oldRetained);
            flushedField.SetValue(null, oldFlushed);
            pendingField.SetValue(null, oldPending);
            ModEntry.ReplayingJournal = false;
            MpOpContext.EndOp();
            HostPeerRegistry.Clear();
            try { if (File.Exists(journalPath)) File.Delete(journalPath); } catch (Exception) { }
        }
    }

    private static void CheckReplayActorCompany()
    {
        SeedCompanies();
        ModEntry.ReplayingJournal = true;

        var forged = new NetMessage
        {
            Type = MsgType.BuildIntent,
            CompanyId = 3,
            ActorPlayerId = 999,
            JoinNonce = "client-forged-nonce",
            OpSeq = 12
        };
        MpOpContext.BeginReplay(forged, TrustedEntry());
        Check("REPLAY: ActorCompany is the trusted header company, not MainRecord/Victim",
            MpOpContext.ActorCompany()?.Guid == ActorGuid);
        var captured = MpOpContext.CaptureJournalActor();
        Check("REPLAY: client ActorPlayerId/JoinNonce/CompanyId are not used",
            MpOpContext.ActorPlayerId == 7 && captured.Nonce == "host-canonical-nonce"
            && captured.CompanyGuid == ActorGuid && MpOpContext.ActorPeerKey == 0
            && !MpOpContext.ReplayHostLocal && !captured.HostLocal);
        MpOpContext.EndOp();
        Check("REPLAY: EndOp clears trusted actor company", MpOpContext.ActorCompany() == null);

        MpOpContext.BeginReplay(forged, TrustedEntry(hostLocal: true));
        Check("REPLAY: host-local journal entry resolves MainRecord only via trusted header",
            MpOpContext.ReplayHostLocal && MpOpContext.ActorCompany()?.Guid == MainGuid);
        MpOpContext.EndOp();

        ModEntry.ReplayingJournal = false;
        Check("LIVE: no operation context still resolves MainRecord as before",
            MpOpContext.ActorCompany()?.Guid == MainGuid);
    }

    private static void CheckResearchUsesReplayActor()
    {
        SeedCompanies();
        CompanyResearch.LoadFrom(new Dictionary<string, List<int>>
        {
            { ActorGuid, new List<int> { 777 } },
            { MainGuid, new List<int>() }
        }, null);
        ModEntry.ReplayingJournal = true;
        var msg = new NetMessage
        {
            Type = MsgType.DeviceRecipeIntent,
            CompanyId = 3,
            ActorPlayerId = 999,
            JoinNonce = "client-forged-nonce"
        };

        MpOpContext.BeginReplay(msg, TrustedEntry());
        string researchedFor = ResearchCompanyHelper.ResolveResearchCompanyGuid();
        Check("RESEARCH: replay resolves the actor company from the trusted header",
            researchedFor == ActorGuid && researchedFor != MainGuid);
        Check("RESEARCH: actor's completed research is visible, MainRecord's is not",
            CompanyResearch.IsCompleted(researchedFor, 777)
            && !CompanyResearch.IsCompleted(MainGuid, 777));
        MpOpContext.EndOp();

        var legacy = new OpJournal.ReplayEntry { Seq = 13, Json = "{}", HasHeader = false };
        MpOpContext.BeginReplay(msg, legacy);
        string legacyGuid = ResearchCompanyHelper.ResolveResearchCompanyGuid();
        Check("RESEARCH: replay without trusted actor does not fall back to MainRecord",
            legacyGuid == null && MpOpContext.ActorCompany() == null);
        MpOpContext.EndOp();
        ModEntry.ReplayingJournal = false;
    }

    private static void CheckLegacyJournalFailClosed()
    {
        string journalPath = Path.Combine(Path.GetTempPath(), "vtmp-replay-legacy-" + Guid.NewGuid().ToString("N") + ".log");
        FieldInfo pathField = typeof(OpJournal).GetField("_journalPath", StaticPrivate);
        Check("REPLAY: legacy journal path hook found", pathField != null);
        if (pathField == null)
        {
            return;
        }
        string oldPath = (string)pathField.GetValue(null);
        try
        {
            File.WriteAllLines(journalPath, new[]
            {
                "{\"s\":5,\"j\":\"{\\\"legacy\\\":1}\"}"
            });
            pathField.SetValue(null, journalPath);
            var entries = OpJournal.LoadDiskReplayEntriesAfter(0);
            Check("REPLAY: legacy line loads as no-header entry",
                entries.Count == 1 && entries[0].Seq == 5 && entries[0].Json == "{\"legacy\":1}"
                && !entries[0].HasHeader && string.IsNullOrEmpty(entries[0].ActorCompanyGuid)
                && string.IsNullOrEmpty(entries[0].Nonce) && !entries[0].HostLocal);
        }
        finally
        {
            pathField.SetValue(null, oldPath);
            try { if (File.Exists(journalPath)) File.Delete(journalPath); } catch (Exception) { }
        }
    }

    private static void CheckSourceGuards()
    {
        string root = FindRoot();
        string journal = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Core", "Journal", "OpJournal.cs"));
        string context = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Core", "Pipeline", "MpOpContext.cs"));
        string replay = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.ClientSession.cs"));
        string update = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Update.cs"));
        string build = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.CommandHelpers.cs"));
        string economy = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Economy", "EconomyIntents.cs"));
        string contracts = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Contracts", "ContractSync.cs"));
        string terrain = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "World", "TerrainSync.cs"));
        string researchHelper = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Patches", "Economy", "Research", "ResearchCompanyHelper.cs"));
        string intents = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Intents.cs"));

        Check("SOURCE: journal entry persists trusted actor header fields",
            journal.Contains("public static List<ReplayEntry> LoadDiskReplayEntriesAfter")
            && journal.Contains("MpOpContext.JournalActor actor")
            && journal.Contains("\\\"a\\\":{entry.ActorPlayerId}")
            && journal.Contains("TryExtractHeader"));
        Check("SOURCE: replay loop restores actor context from envelope",
            replay.Contains("LoadDiskReplayEntriesAfter(lastSavedWorldSeq)")
            && replay.Contains("MpOpContext.BeginReplay(message, entry)"));
        Check("SOURCE: ActorCompany replay branch is fail-closed without header company",
            context.Contains("ModEntry.ReplayingJournal")
            && context.Contains("_trustedActorCompanyGuid")
            && context.Contains("replay entry without trusted actor company")
            && context.Contains("ReplayHostLocal"));
        Check("SOURCE: live host command validates actor fields and canonical nonce",
            update.Contains("HostCommandActorFieldsMatch")
            && update.Contains("nonce is not the peer's canonical nonce")
            && update.Contains("CaptureJournalActor()")
            && update.Contains("OpJournal.Append(appliedWorldSeq, json, journalActor)"));
        Check("SOURCE: replay attribution no longer trusts client company/contract fields",
            !build.Contains("dtoCompanyId != 0 && ReplayingJournal")
            && !economy.Contains("CompanyRegistry.IsSeparate && msg.CompanyId != 0")
            && !contracts.Contains("ReplayingJournal && !string.IsNullOrEmpty(msg.ContractActorGuid)")
            && !terrain.Contains("CompanyResolver.Resolve(msg.CompanyId)"));
        Check("SOURCE: research helper uses replay actor company and fails closed",
            researchHelper.Contains("if (ModEntry.ReplayingJournal")
            && researchHelper.Contains("return null;")
            && intents.Contains("recipe replay without trusted actor company"));
    }

    private static string FindRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir, "src", "VoxelTycoonMP.csproj")))
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir);
        }
        return Directory.GetCurrentDirectory();
    }
}
