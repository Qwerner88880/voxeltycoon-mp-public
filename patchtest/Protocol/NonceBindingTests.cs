using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// VT205-06: JoinNonce публичен и приходит в broadcast — он не может быть ключом
// владения pending-операциями. Проверяем fail-closed привязку nonce к пиру в
// OperationStreams/воротах хоста, изоляцию OutcomeQuery/OperationSummary/RemovalStatus
// и усиленную клиентскую проверку подтверждений (актёр/вид/поздний терминальный ack).
internal static class NonceBindingTests
{
    private static int _failed;
    private static float _clock;

    private const int PeerA = 88401;
    private const int PeerB = 88402;
    private const string NonceA = "nonce-victim-a";
    private const string NonceB = "nonce-attacker-b";

    private static readonly ConcurrentQueue<string> VictimFrames = new();
    private static readonly ConcurrentQueue<string> AttackerFrames = new();

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- VT205-06 nonce-to-peer binding --");

        NetSession savedNet = ModEntry.Net;
        bool savedHost = SharedState.Get<bool>("VTMP.IsHost");
        bool savedActive = SharedState.Get<bool>("VTMP.IsActive");
        SessionRole savedRole = SessionController.Role;
        SessionState savedState = SessionController.State;
        int savedMyPlayerId = MultiplayerState.MyPlayerId;
        string savedClientNonce = SharedState.Get<string>("VTMP.ClientJoinNonce");
        long savedClientWorldSeq = MultiplayerState.ClientWorldSeq;
        Func<float> savedClock = HostRequestThrottle.Clock;

        NetSession.PeerSenders.TryRemove(PeerA, out var savedSenderA);
        NetSession.PeerSenders.TryRemove(PeerB, out var savedSenderB);

        try
        {
            NetSession.StopOutbox();
            HostRequestThrottle.Clock = () => _clock;
            _clock = 1000f;
            HostRequestThrottle.Reset();

            CheckStreamBinding();
            CheckHostCommandGate();
            CheckOutcomeQueryIsolation();
            CheckClientConfirmationValidation();
            CheckRemovalOutcomeIsolation();
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  nonce binding suite crashed: " + ex);
            return 1;
        }
        finally
        {
            NetSession.StopOutbox();
            NetSession.PeerSenders.TryRemove(PeerA, out _);
            NetSession.PeerSenders.TryRemove(PeerB, out _);
            if (savedSenderA != null) NetSession.PeerSenders[PeerA] = savedSenderA;
            if (savedSenderB != null) NetSession.PeerSenders[PeerB] = savedSenderB;
            ModEntry.Net = savedNet;
            SharedState.Set("VTMP.IsHost", savedHost);
            SharedState.Set("VTMP.IsActive", savedActive);
            SessionController.Transition(savedRole, savedState, "nonce-binding-test-restore");
            MultiplayerState.MyPlayerId = savedMyPlayerId;
            SharedState.Set("VTMP.ClientJoinNonce", savedClientNonce);
            MultiplayerState.ClientWorldSeq = savedClientWorldSeq;
            HostRequestThrottle.Clock = savedClock;
            HostRequestThrottle.Reset();
            MpTaint.Reset();
            PendingCommands.Reset();
            RemovalPlanStore.Clear();
            HostPeerRegistry.Clear();
            OperationStreams.OnWorldStarted();
            MpOpContext.EndOp();
        }
    }

    // ── OperationStreams: nonce — свойство потока, чужой/пустой nonce fail-closed ──
    private static void CheckStreamBinding()
    {
        OperationStreams.OnWorldStarted();
        HostPeerRegistry.Clear();

        OperationStreams.RegisterPeer(PeerA, NonceA);
        OperationStreams.RegisterPeer(PeerB, NonceB);
        int playerA = OperationStreams.PlayerIdOf(PeerA);
        int playerB = OperationStreams.PlayerIdOf(PeerB);

        Check("STREAM: both peers have distinct PlayerIds",
            playerA > 0 && playerB > 0 && playerA != playerB);
        Check("STREAM: IsNonceOfPeer/NonceOfPeer expose the per-peer binding",
            OperationStreams.NonceOfPeer(PeerA) == NonceA
            && OperationStreams.IsNonceOfPeer(PeerA, NonceA)
            && !OperationStreams.IsNonceOfPeer(PeerA, NonceB)
            && !OperationStreams.IsNonceOfPeer(PeerB, NonceA));

        string hashVictim = OperationStreams.HashOf("{\"victim\":1}");
        string hashAttacker = OperationStreams.HashOf("{\"attacker\":7}");
        Check("STREAM: victim Begin with own nonce proceeds",
            OperationStreams.Begin(PeerA, NonceA, 1, hashVictim, out _) == OperationStreams.Verdict.Proceed);
        long worldBefore = OperationStreams.WorldSeq;

        Check("STREAM: attacker Begin with victim nonce -> NoStream (no fallback to sender stream)",
            OperationStreams.Begin(PeerB, NonceA, 1, hashVictim, out _) == OperationStreams.Verdict.NoStream);
        Check("STREAM: empty nonce fails closed",
            OperationStreams.Begin(PeerB, "", 5, hashAttacker, out _) == OperationStreams.Verdict.NoStream);
        Check("STREAM: unknown nonce fails closed",
            OperationStreams.Begin(PeerB, "nonce-not-registered", 5, hashAttacker, out _) == OperationStreams.Verdict.NoStream);

        OperationStreams.Complete(PeerB, NonceA, 1, true, out _);
        Check("STREAM: foreign Complete does not resolve victim pending op",
            OperationStreams.Begin(PeerA, NonceA, 1, hashVictim, out _) == OperationStreams.Verdict.DuplicatePending
            && OperationStreams.WorldSeq == worldBefore);

        Check("STREAM: attacker's own nonce still opens its own stream",
            OperationStreams.Begin(PeerB, NonceB, 7, hashAttacker, out _) == OperationStreams.Verdict.Proceed);
        OperationStreams.Complete(PeerB, NonceB, 7, true, out long attackerWorldSeq);
        Check("STREAM: attacker's own Complete resolves with own nonce",
            attackerWorldSeq > 0
            && OperationStreams.Begin(PeerB, NonceB, 7, hashAttacker, out _) == OperationStreams.Verdict.DuplicateApplied);

        OperationStreams.Complete(PeerA, NonceA, 1, true, out long victimWorldSeq);
        Check("STREAM: victim's own Complete resolves with own nonce",
            victimWorldSeq > 0
            && OperationStreams.Begin(PeerA, NonceA, 1, hashVictim, out _) == OperationStreams.Verdict.DuplicateApplied
            && OperationStreams.Begin(PeerA, NonceA, 1, hashVictim, out _) == OperationStreams.Verdict.DuplicateApplied);

        // ── сводка: только владелец потока ──
        var seqsA = new List<long>();
        var outcomesA = new List<byte>();
        var worldA = new List<long>();
        OperationStreams.GetSummary(PeerB, NonceA, seqsA, outcomesA, worldA);
        Check("SUMMARY: peer B with victim nonce gets nothing", seqsA.Count == 0);

        OperationStreams.GetSummary(PeerA, NonceA, seqsA, outcomesA, worldA);
        Check("SUMMARY: owner peer A with own nonce sees its own op",
            seqsA.Count == 1 && seqsA[0] == 1 && outcomesA[0] == 1 && worldA[0] == victimWorldSeq);

        var seqsB = new List<long>();
        var outcomesB = new List<byte>();
        var worldB = new List<long>();
        OperationStreams.GetSummary(PeerB, NonceB, seqsB, outcomesB, worldB);
        Check("SUMMARY: peer B sees only its own stream",
            seqsB.Count == 1 && seqsB[0] == 7
            && !seqsB.Contains(1L));

        // ── rejoin/переподключение: у пира новый nonce → новый поток, старый nonce мёртв ──
        const string nonceA2 = "nonce-victim-a-rejoined";
        OperationStreams.RegisterPeer(PeerA, nonceA2);
        Check("RECONNECT: each peer's new own nonce opens a fresh accepted stream",
            OperationStreams.NonceOfPeer(PeerA) == nonceA2
            && OperationStreams.Begin(PeerA, nonceA2, 1, hashVictim, out _) == OperationStreams.Verdict.Proceed);
        Check("RECONNECT: previous nonce no longer resolves after rejoin",
            OperationStreams.Begin(PeerA, NonceA, 9, hashVictim, out _) == OperationStreams.Verdict.NoStream);
    }

    // ── Host: ворота команды сверяют nonce с HostPeerRegistry до Begin ──
    private static void CheckHostCommandGate()
    {
        OperationStreams.OnWorldStarted();
        HostPeerRegistry.Clear();
        HostPeerRegistry.Open(PeerA, "Victim", NonceA);
        HostPeerRegistry.MarkReady(PeerA, out _);
        HostPeerRegistry.Open(PeerB, "Attacker", NonceB);
        HostPeerRegistry.MarkReady(PeerB, out _);
        OperationStreams.RegisterPeer(PeerA, NonceA);
        OperationStreams.RegisterPeer(PeerB, NonceB);
        int playerA = OperationStreams.PlayerIdOf(PeerA);

        ModEntry.Net = new NetSession();
        SharedState.Set("VTMP.IsHost", true);
        SharedState.Set("VTMP.IsActive", true);
        SessionController.Transition(SessionRole.Host, SessionState.Hosting, "nonce-binding-test");
        MpTaint.Reset();

        MethodInfo admitted = typeof(ModEntry).GetMethod("HostCommandAdmitted",
            BindingFlags.NonPublic | BindingFlags.Static);
        Check("GATE: HostCommandAdmitted found", admitted != null);
        if (admitted == null)
        {
            return;
        }

        string hashVictim = OperationStreams.HashOf("{\"victimPending\":1}");
        Check("GATE: victim has a pending op K=1",
            OperationStreams.Begin(PeerA, NonceA, 1, hashVictim, out _) == OperationStreams.Verdict.Proceed);

        var forged = new NetMessage
        {
            Type = MsgType.DemolishConfirmed,
            OpSeq = 1,
            JoinNonce = NonceA,
            ActorPlayerId = playerA
        };
        string forgedJson = MpJson.Serialize(forged);

        Check("GATE: HasCanonicalPeerNonce rejects foreign nonce",
            !ModEntry.HasCanonicalPeerNonce(forged, PeerB, out _));
        Check("GATE: HasCanonicalPeerNonce accepts peer's own nonce",
            ModEntry.HasCanonicalPeerNonce(new NetMessage { OpSeq = 1, JoinNonce = NonceA }, PeerA, out string canonical)
            && canonical == NonceA);

        object verdict = admitted.Invoke(null, new object[] { forged, PeerB, forgedJson });
        Check("GATE: attacker's foreign-nonce command is rejected before Begin",
            verdict is bool accepted && !accepted);
        Check("GATE: victim's pending op is still pending (no forged Applied/Rejected)",
            OperationStreams.Begin(PeerA, NonceA, 1, hashVictim, out _) == OperationStreams.Verdict.DuplicatePending);
        string hashForged = OperationStreams.HashOf(forgedJson);
        Check("GATE: no op record leaked into attacker's own stream",
            OperationStreams.Begin(PeerB, NonceB, 1, hashForged, out _) == OperationStreams.Verdict.Proceed);
        Check("GATE: attacker's stream PlayerId is not the victim's",
            OperationStreams.PlayerIdOf(PeerB) != playerA);

        var valid = new NetMessage
        {
            Type = MsgType.BuildIntent,
            OpSeq = 5,
            JoinNonce = NonceB,
            ActorPlayerId = playerA // клиентская заявка не должна влиять на приём: nonce — свой
        };
        object validVerdict = admitted.Invoke(null, new object[] { valid, PeerB, MpJson.Serialize(valid) });
        Check("GATE: peer's own nonce is admitted (normal flow preserved)",
            validVerdict is bool validAccepted && validAccepted);

        var mismatched = new NetMessage
        {
            Type = MsgType.BuildIntent,
            OpSeq = 6,
            JoinNonce = NonceB
        };
        object mismatchedVerdict = admitted.Invoke(null, new object[] { mismatched, PeerA, MpJson.Serialize(mismatched) });
        Check("GATE: victim's peer binding does not accept a foreign nonce either",
            mismatchedVerdict is bool mismatchedAccepted && !mismatchedAccepted);
    }

    // ── OutcomeQuery: nonce из сообщения игнорируется, сводка адресуется владельцу ──
    private static void CheckOutcomeQueryIsolation()
    {
        OperationStreams.OnWorldStarted();
        HostPeerRegistry.Clear();
        HostPeerRegistry.Open(PeerA, "Victim", NonceA);
        HostPeerRegistry.MarkReady(PeerA, out _);
        HostPeerRegistry.Open(PeerB, "Attacker", NonceB);
        HostPeerRegistry.MarkReady(PeerB, out _);
        OperationStreams.RegisterPeer(PeerA, NonceA);
        OperationStreams.RegisterPeer(PeerB, NonceB);

        string hashVictim = OperationStreams.HashOf("{\"victim\":1}");
        string hashAttacker = OperationStreams.HashOf("{\"attacker\":7}");
        OperationStreams.Begin(PeerA, NonceA, 1, hashVictim, out _);
        OperationStreams.Complete(PeerA, NonceA, 1, true, out _);
        OperationStreams.Begin(PeerB, NonceB, 7, hashAttacker, out _);
        OperationStreams.Complete(PeerB, NonceB, 7, true, out _);

        Drain(VictimFrames);
        Drain(AttackerFrames);
        NetSession.PeerSenders[PeerA] = (kind, payload) => VictimFrames.Enqueue(Encoding.UTF8.GetString(payload));
        NetSession.PeerSenders[PeerB] = (kind, payload) => AttackerFrames.Enqueue(Encoding.UTF8.GetString(payload));

        MethodInfo query = typeof(ModEntry).GetMethod("HandleCase_OutcomeQuery",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Check("OUTCOME: HandleCase_OutcomeQuery found", query != null);
        if (query == null)
        {
            return;
        }
        var instance = (ModEntry)RuntimeHelpers.GetUninitializedObject(typeof(ModEntry));
        HostRequestThrottle.Reset();
        _clock += 10f;

        // Атакующий шлёт nonce жертвы: сводка обязана прийти адресно ему и содержать
        // только его собственный поток (seq 7), а не 128 исходов жертвы (seq 1).
        query.Invoke(instance, new object[]
        {
            new NetMessage { Type = MsgType.OutcomeQuery, JoinNonce = NonceA }, PeerB
        });
        NetMessage attackerSummary = WaitForType(AttackerFrames, MsgType.OperationSummary, 3000);
        Check("OUTCOME: attacker gets an OperationSummary addressed by its own canonical nonce",
            attackerSummary != null
            && attackerSummary.JoinNonce == NonceB
            && attackerSummary.SummaryOpSeqs != null
            && Array.IndexOf(attackerSummary.SummaryOpSeqs, 7L) >= 0
            && Array.IndexOf(attackerSummary.SummaryOpSeqs, 1L) < 0);
        Thread.Sleep(100);
        Check("OUTCOME: victim receives nothing for the attacker's foreign-nonce query",
            !HasType(VictimFrames, MsgType.OperationSummary));

        // Жертва шлёт мусорный nonce: хост всё равно берёт её канонический nonce из реестра.
        HostRequestThrottle.Reset();
        _clock += 10f;
        query.Invoke(instance, new object[]
        {
            new NetMessage { Type = MsgType.OutcomeQuery, JoinNonce = NonceB }, PeerA
        });
        NetMessage victimSummary = WaitForType(VictimFrames, MsgType.OperationSummary, 3000);
        Check("OUTCOME: victim's query is answered with its own canonical nonce regardless of message field",
            victimSummary != null
            && victimSummary.JoinNonce == NonceA
            && Array.IndexOf(victimSummary.SummaryOpSeqs, 1L) >= 0
            && Array.IndexOf(victimSummary.SummaryOpSeqs, 7L) < 0);
    }

    // ── Клиент: подтверждение должно совпасть по nonce+актёру+виду; поздний ack важнее Applied ──
    private static void CheckClientConfirmationValidation()
    {
        MultiplayerState.MyPlayerId = 7;
        SharedState.Set("VTMP.ClientJoinNonce", "local-client-nonce");

        var mine = new NetMessage { OpSeq = 42, JoinNonce = "local-client-nonce", ActorPlayerId = 7 };
        Check("CLIENT: own confirmation matches nonce+actor",
            PendingCommands.IsOwnConfirmation(mine, "local-client-nonce", 7));
        Check("CLIENT: foreign actor with same public nonce is not own",
            !PendingCommands.IsOwnConfirmation(
                new NetMessage { OpSeq = 42, JoinNonce = "local-client-nonce", ActorPlayerId = 8 },
                "local-client-nonce", 7));
        Check("CLIENT: wrong nonce / zero seq / unknown own id are not own",
            !PendingCommands.IsOwnConfirmation(
                new NetMessage { OpSeq = 42, JoinNonce = "other-nonce", ActorPlayerId = 7 },
                "local-client-nonce", 7)
            && !PendingCommands.IsOwnConfirmation(
                new NetMessage { OpSeq = 0, JoinNonce = "local-client-nonce", ActorPlayerId = 7 },
                "local-client-nonce", 7)
            && !PendingCommands.IsOwnConfirmation(mine, "local-client-nonce", 0));

        // Вне Unity Time.unscaledTime недоступен, поэтому состояние PendingCommands
        // проверяем через чистые правила (вид подтверждения/поздний ack), а связку
        // гейтов — по исходникам: сами пути OnSent/OnAck дёргают UnityEngine.Time.
        Check("CLIENT: BuildIntent is confirmed only by BuildConfirmed (not a foreign world frame)",
            PendingCommands.IsConfirmationOfKind(MsgType.BuildIntent, MsgType.BuildConfirmed)
            && !PendingCommands.IsConfirmationOfKind(MsgType.BuildIntent, MsgType.DemolishConfirmed)
            && !PendingCommands.IsConfirmationOfKind(MsgType.BuildIntent, MsgType.TrackBuildConfirmed));
        Check("CLIENT: TrackBuildConfirmed/DemolishConfirmed map only to their own echo kind",
            PendingCommands.IsConfirmationOfKind(MsgType.TrackBuildConfirmed, MsgType.TrackBuildConfirmed)
            && !PendingCommands.IsConfirmationOfKind(MsgType.TrackBuildConfirmed, MsgType.DemolishConfirmed)
            && !PendingCommands.IsConfirmationOfKind(MsgType.DemolishConfirmed, MsgType.TrackBuildConfirmed)
            && PendingCommands.IsConfirmationOfKind(MsgType.DemolishConfirmed, MsgType.DemolishConfirmed));
        Check("CLIENT: ack-only/optimistic ops are never confirmed by an arbitrary world frame",
            !PendingCommands.IsConfirmationOfKind(MsgType.LoanIntent, MsgType.BuildConfirmed)
            && !PendingCommands.IsConfirmationOfKind(MsgType.TerrainEditIntent, MsgType.TrackBuildConfirmed));
        Check("CLIENT: late terminal/refresh ack after Applied is re-resolved; Ok/NoStream are not",
            PendingCommands.IsLateAckAfterApplied(NetSession.OpResultCodes.Rejected)
            && PendingCommands.IsLateAckAfterApplied(NetSession.OpResultCodes.StaleVersion)
            && PendingCommands.IsLateAckAfterApplied(NetSession.OpResultCodes.ContentMismatch)
            && PendingCommands.IsLateAckAfterApplied(NetSession.OpResultCodes.DeferredExpired)
            && PendingCommands.IsLateAckAfterApplied(NetSession.OpResultCodes.NeedsRefresh)
            && !PendingCommands.IsLateAckAfterApplied(NetSession.OpResultCodes.Ok)
            && !PendingCommands.IsLateAckAfterApplied(NetSession.OpResultCodes.NoStream));

        var summary = new NetMessage { Type = MsgType.OperationSummary, JoinNonce = "local-client-nonce" };
        Check("CLIENT: OperationSummary must carry my nonce",
            PendingCommands.IsOwnOperationSummary(summary, "local-client-nonce")
            && !PendingCommands.IsOwnOperationSummary(summary, "other-nonce")
            && !PendingCommands.IsOwnOperationSummary(
                new NetMessage { Type = MsgType.OperationSummary, JoinNonce = "other-nonce" }, "local-client-nonce")
            && !PendingCommands.IsOwnOperationSummary(summary, ""));

        CheckSourceGuards();
    }

    private static void CheckSourceGuards()
    {
        string root = FindRoot();
        string pending = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Core", "Pipeline", "PendingCommands.cs"));
        string update = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Update.cs"));
        string session = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Handlers.Session.cs"));
        string streams = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Core", "Pipeline", "OperationStreams.cs"));
        string recovery = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.DependencyRecovery.cs"));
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

    // ── RemovalStatus: исход привязан к пиру, а не только к публичному nonce+requestId ──
    private static void CheckRemovalOutcomeIsolation()
    {
        RemovalPlanStore.Clear();
        const int requestId = 11;
        RemovalPlanStore.Complete(0, ApplyResult.Applied, requestId, NonceA, PeerA);
        Check("REMOVAL: outcome is readable by its owner peer+nonce",
            RemovalPlanStore.TryGetOutcomeByRequest(PeerA, NonceA, requestId, out var ownOutcome)
            && ownOutcome == ApplyResult.Applied);
        Check("REMOVAL: foreign peer cannot read victim outcome even with the victim's public nonce",
            !RemovalPlanStore.TryGetOutcomeByRequest(PeerB, NonceA, requestId, out _));
        Check("REMOVAL: foreign peer's own nonce+requestId does not alias the victim's outcome",
            !RemovalPlanStore.TryGetOutcomeByRequest(PeerB, NonceB, requestId, out _));
    }

    private static void Drain(ConcurrentQueue<string> queue)
    {
        while (queue.TryDequeue(out _))
        {
        }
    }

    private static bool HasType(ConcurrentQueue<string> queue, MsgType type)
    {
        bool found = false;
        while (queue.TryDequeue(out string json))
        {
            try
            {
                var message = MpJson.Deserialize<NetMessage>(json);
                if (message != null && message.Type == type)
                {
                    found = true;
                }
            }
            catch (Exception)
            {
                // нечитаемый кадр не является искомым типом
            }
        }
        return found;
    }

    private static NetMessage WaitForType(ConcurrentQueue<string> queue, MsgType type, int timeoutMs)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            while (queue.TryDequeue(out string json))
            {
                NetMessage message = null;
                try
                {
                    message = MpJson.Deserialize<NetMessage>(json);
                }
                catch (Exception)
                {
                    // нечитаемый кадр пропускаем
                }
                if (message != null && message.Type == type)
                {
                    return message;
                }
            }
            Thread.Sleep(20);
        }
        return null;
    }
}
