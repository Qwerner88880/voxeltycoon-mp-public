using System;
using System.IO;

namespace PatchTest;

// Проверки, которым не нужны файлы игры: их же собирает hosttest и запускает GitHub.
internal static partial class NonceBindingTests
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
        string pending = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Core", "Pipeline", "PendingCommands.cs"));
        string update = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Update.cs"));
        string session = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Handlers.Session.cs"));
        string streams = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Core", "Pipeline", "OperationStreams.cs"));
        string recovery = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Core", "Deferred", "ModEntry.DependencyRecovery.cs"));
        string removalHost = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "World", "RemovalFlow", "RemovalFlow.Host.cs"));
        string removalStore = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "World", "RemovalFlow", "RemovalPlanStore.cs"));

        Check("SOURCE: OperationStreams.Resolve has no foreign-nonce fallback to sender stream",
            !streams.Contains("резолв в его собственный поток")
            && streams.Contains("прислал чужой nonce — отказ (fail-closed)"));
        Check("SOURCE: host command gate and BeginHostOperation both use HasCanonicalPeerNonce",
            update.Contains("if (!HasCanonicalPeerNonce(netMessage, peerKey, out _))")
            && update.Contains("if (!HasCanonicalPeerNonce(netMessage, peerKey, out string canonicalNonce))")
            && Count(update, "HasCanonicalPeerNonce(") >= 3);
        Check("SOURCE: FinishClientConfirmation requires nonce+actor and passes the confirmation kind",
            update.Contains("PendingCommands.IsOwnConfirmation(netMessage, MultiplayerState.ClientJoinNonce, MultiplayerState.MyPlayerId)")
            && update.Contains("PendingCommands.OnConfirmed(netMessage.OpSeq, netMessage.Type);"));
        Check("SOURCE: OnConfirmed validates confirmation kind before applying",
            pending.Contains("if (!IsConfirmationOfKind(pending.Kind, confirmationType))")
            && pending.Contains("public static void OnConfirmed(long opSeq, MsgType confirmationType)"));
        Check("SOURCE: late ack after Applied is re-resolved instead of being dropped",
            pending.Contains("if (!IsLateAckAfterApplied(resultCode))")
            && pending.Contains("pending.State = State.Sent;"));
        Check("SOURCE: OutcomeQuery/OperationSummary use canonical peer nonce and address the response",
            session.Contains("SendOperationSummary(senderPeerKey);")
            && session.Contains("PendingCommands.IsOwnOperationSummary(msg, MultiplayerState.ClientJoinNonce)")
            && session.Contains("HostPeerRegistry.Find(senderPeerKey)?.JoinNonce")
            && recovery.Contains("JoinNonce = nonce,"));
        Check("SOURCE: RemovalStatus/outcomes are bound to the peer (peerKey) and canonical nonce",
            removalHost.Contains("HostPeerRegistry.Find(peerKey)?.JoinNonce")
            && removalHost.Contains("RemovalPlanStore.TryGetOutcomeByRequest(peerKey, peerNonce, msg.RequestId, out var outcome)")
            && removalStore.Contains("OutcomeKey(int peerKey, string joinNonce, int requestId)")
            && removalStore.Contains("peerKey = plan.PeerKey;"));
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
