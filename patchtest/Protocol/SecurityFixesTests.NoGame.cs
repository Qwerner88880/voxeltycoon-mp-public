using System;
using System.IO;

namespace PatchTest;

// Проверки, которым не нужны файлы игры: их же собирает hosttest и запускает GitHub.
internal static partial class SecurityFixesTests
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
        string replay = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Net", "Session", "HostPeerRegistry.cs"));
        string replayState = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Net", "Session", "HostPeerState.cs"));
        string streams = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Core", "Pipeline", "OperationStreams.cs"));
        string hello = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Handlers.Session.cs"));
        string intents = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Intents.cs"))
            + File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Economy", "DeviceIntents.cs"))
            + File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Economy", "StorageLinkIntents.cs"))
            + File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Economy", "MoneyIntents.cs"))
            + File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Vehicles", "VehicleIntents.cs"))
            + File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Vehicles", "ReplacementSettingsIntents.cs"));
        string policy = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Economy", "ReplacementPolicy.cs"));

        Check("S-01: OpJournal has retained-character cap and resets it",
            journal.Contains("MaxRetainedChars")
            && journal.Contains("_retainedChars > MaxRetainedChars")
            && Count(journal, "_retainedChars = 0") >= 3
            && journal.Contains("MaxJournalFileBytes")
            && journal.Contains("InvalidateOversizedJournal")
            && journal.Contains("entries.RemoveRange(0, remove)")
            && journal.Contains("RejectOversizedJournalForLoad"));
        Check("S-02: replay queue has byte cap, clears backlog and tracks ReplayBytes",
            replay.Contains("MaxReplayBytesPerPeer")
            && replay.Contains("peer.ReplayBytes + cost > MaxReplayBytesPerPeer")
            && replay.Contains("peer.ReplayBytes = 0")
            && replayState.Contains("ReplayBytes"));
        Check("S-03: coop rejects per-company guid and policy keys are bounded",
            intents.Contains("REPLACEMENT-SETTINGS-DENIED: per-company guid is not valid in coop mode")
            && intents.Contains("ReplacementPolicy.GetOrCreate(companyGuid)")
            && intents.Contains("if (policy == null)")
            && policy.Contains("MaxPolicyKeyLength")
            && policy.Contains("MaxPolicies"));
        Check("S-04/S-06: operation stream has owner identity and nonce cap",
            streams.Contains("OwnerSteamId")
            && streams.Contains("OwnerGuid")
            && streams.Contains("SameStreamOwner")
            && streams.Contains("foreign identity")
            && streams.Contains("MaxJoinNonceLength")
            && streams.Contains("RemoveDeadStreamsOfSameOwnerLocked")
            && replay.Contains("OperationStreams.ForgetPeer(expired[i])"));
        Check("S-07: Hello bounds name/guid/nonce before use and canonicalizes guid",
            hello.Contains("MaxHelloPlayerNameLength")
            && hello.Contains("MaxHelloIdentityGuidLength")
            && hello.Contains("MaxHelloJoinNonceLength")
            && hello.Contains("Guid.TryParseExact(msg.PlayerIdentityGuid, \"N\"")
            && hello.Contains("MpUi.Sanitize(msg.PlayerName, MaxHelloPlayerNameLength)")
            && hello.Contains("msg.PlayerIdentityGuid = Guid.NewGuid().ToString(\"N\")")
            && streams.Contains("RebindOwner")
            && File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Steam", "SteamIdentityRegistry.cs"))
                .Contains("OperationStreams.RebindOwner(peerKey, steamId, boundGuid)"));
    }

    private static int Count(string text, string value)
    {
        int count = 0, at = 0;
        while ((at = text.IndexOf(value, at, StringComparison.Ordinal)) >= 0)
        {
            count++;
            at += value.Length;
        }
        return count;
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
