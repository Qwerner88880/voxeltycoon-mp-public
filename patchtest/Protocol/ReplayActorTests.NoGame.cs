using System;
using System.IO;

namespace PatchTest;

// Проверки, которым не нужны файлы игры: их же собирает hosttest и запускает GitHub.
internal static partial class ReplayActorTests
{
    /// <summary>Только проверки этого файла; полный набор — Run().</summary>
    public static int RunWithoutGame()
    {
        _failed = 0;
        CheckSourceGuards();
        return _failed;
    }

    private static int _failed;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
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
        string intents = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Intents.cs"))
            + File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Economy", "DeviceIntents.cs"))
            + File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Economy", "StorageLinkIntents.cs"))
            + File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Economy", "MoneyIntents.cs"))
            + File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Vehicles", "VehicleIntents.cs"))
            + File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Vehicles", "ReplacementSettingsIntents.cs"));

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
