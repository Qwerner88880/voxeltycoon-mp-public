using System;
using System.IO;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Triage независимого security-прохода v199: подтверждённые S-01/S-02/S-03/
// S-04/S-06/S-07 закрыты в этом PR. Тесты — детерминированные, без Unity.
internal static class SecurityFixesTests
{
    private static int _failed;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- Security review v199 triage fixes --");
        try
        {
            CheckSourceGuards();
            CheckStreamOwnerBinding();
            CheckReplacementPolicyCaps();
            CheckReplayByteCap();
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  security fixes suite crashed: " + ex);
            return 1;
        }
        finally
        {
            OperationStreams.OnWorldStarted();
            ReplacementPolicy.Reset();
            HostPeerRegistry.Clear();
        }
    }

    private static void CheckSourceGuards()
    {
        string root = FindRoot();
        string journal = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Core", "Journal", "OpJournal.cs"));
        string replay = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Net", "Session", "HostPeerRegistry.cs"));
        string replayState = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Net", "Session", "HostPeerState.cs"));
        string streams = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Core", "Pipeline", "OperationStreams.cs"));
        string hello = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Handlers.Session.cs"));
        string intents = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Intents.cs"));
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

    private static void CheckStreamOwnerBinding()
    {
        OperationStreams.OnWorldStarted();
        const int peerA = 88101;
        const int peerB = 88102;
        const string nonce = "owner-nonce-1";
        Check("S-04: first stream owner binds",
            OperationStreams.RegisterPeer(peerA, nonce, 101UL, "guid-owner"));
        int ownerPlayerId = OperationStreams.PlayerIdOf(peerA);
        Check("S-04: foreign identity cannot resume nonce",
            !OperationStreams.RegisterPeer(peerB, nonce, 202UL, "guid-other")
            && OperationStreams.PlayerIdOf(peerB) == 0
            && OperationStreams.PlayerIdOf(peerA) == ownerPlayerId);
        Check("S-04: same identity may resume its own stream",
            OperationStreams.RegisterPeer(peerB, nonce, 101UL, "guid-owner")
            && OperationStreams.PlayerIdOf(peerB) == ownerPlayerId);
        Check("S-06: malformed/oversized nonce is rejected before creating a stream",
            !OperationStreams.RegisterPeer(peerB + 1, new string('x', 129), 101UL, "guid-owner")
            && OperationStreams.PlayerIdOf(peerB + 1) == 0);
        OperationStreams.ForgetPeer(peerB);
    }

    private static void CheckReplacementPolicyCaps()
    {
        ReplacementPolicy.Reset();
        Check("S-03: overlong policy key is rejected",
            ReplacementPolicy.GetOrCreate(new string('g', 129)) == null);
        Check("S-03: ordinary policy key works", ReplacementPolicy.GetOrCreate("valid-guid") != null);
    }

    private static void CheckReplayByteCap()
    {
        HostPeerRegistry.Clear();
        const int peer = 88201;
        HostPeerRegistry.Open(peer, "ReplayTest", "replay-nonce");
        string big = new string('x', 9 * 1024 * 1024); // ReplayCost ≈ 18 MiB > 16 MiB cap
        HostPeerRegistry.EnqueueReplay(peer, big);
        var state = HostPeerRegistry.Find(peer);
        Check("S-02: oversized replay frame trips overflow and frees queue",
            state != null && state.ReplayOverflow && state.Replay.Count == 0 && state.ReplayBytes == 0);
        HostPeerRegistry.Remove(peer);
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
