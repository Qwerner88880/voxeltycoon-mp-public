using System;
using System.IO;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Triage независимого security-прохода v199: подтверждённые S-01/S-02/S-03/
// S-04/S-06/S-07 закрыты в этом PR. Тесты — детерминированные, без Unity.
internal static partial class SecurityFixesTests
{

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
}
