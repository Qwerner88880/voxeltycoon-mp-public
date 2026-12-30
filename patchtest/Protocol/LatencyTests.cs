using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using VoxelTycoonMP.Net;
using VoxelTycoonMP;

namespace PatchTest;

// v93-latency: headless-тесты пер-пирового outbox (B) и предпроверки (C).
// Реальный воркер работает параллельно — тесты polls с таймаутом.
internal static class LatencyTests
{
    private static int _failed;

    // ИМЯ критично: воркер ловит SNS-лимит по имени типа (кросс-копия)
    public sealed class SnsSendLimitException : Exception { }

    public static int Run()
    {
        _failed = 0;
        const int peerSlow = 9101;
        const int peerFast = 9102;

        // чистое состояние
        NetSession.StopOutbox();
        NetSession.PeerSenders[peerSlow] = (k, p) => throw new SnsSendLimitException();
        var delivered = new System.Collections.Concurrent.ConcurrentQueue<string>();
        NetSession.PeerSenders[peerFast] = (k, p) => delivered.Enqueue(System.Text.Encoding.UTF8.GetString(p));

        // ---- Т1: медленный пир не блокирует второго ----
        NetSession.SendReliableWithRetry(peerSlow, NetSession.FrameKindJson,
            System.Text.Encoding.UTF8.GetBytes("slow-1"), blocking: false, context: "T1-slow");
        NetSession.SendReliableWithRetry(peerFast, NetSession.FrameKindJson,
            System.Text.Encoding.UTF8.GetBytes("fast-1"), blocking: false, context: "T1-fast");
        bool fastDelivered = WaitFor(() => delivered.Count >= 1, 3000);
        Check("slow peer (SNS limit) does NOT block fast peer delivery", fastDelivered);

        // ---- Т2: parked НЕ обгоняется (даже prio) ----
        // Только РЕАЛЬНЫЙ воркер: ручные проходы рядом с ним гонятся за
        // parked-элементом (двойная отправка); в проде воркер один.
        NetSession.StopOutbox();
        delivered.Clear();
        var slowBox = InvokeGetPeerOutbox(peerSlow);
        NetSession.SendReliableWithRetry(peerSlow, NetSession.FrameKindJson,
            System.Text.Encoding.UTF8.GetBytes("mandatory-1"), blocking: false, context: "T2-mandatory");
        bool parkedOk = WaitFor(() => ParkedCount(slowBox) > 0, 3000);
        Check("SNS-limited item is parked", parkedOk);
        NetSession.SendReliableWithRetry(peerSlow, NetSession.FrameKindJson,
            System.Text.Encoding.UTF8.GetBytes("prio-should-not-pass"), blocking: false, context: "T2-prio", priority: true);
        System.Threading.Thread.Sleep(1200); // воркер ретраит mandatory (кидает) — prio не должен пройти (запас под нагрузкой)
        Check("parked mandatory is NOT overtaken even by prio", delivered.Count == 0 && ParkedCount(slowBox) > 0);
        // сендер зовётся из потока outbox-воркера, а читаем из потока теста — только ConcurrentQueue
        var order = new System.Collections.Concurrent.ConcurrentQueue<string>();
        NetSession.PeerSenders[peerSlow] = (k, p) => order.Enqueue(System.Text.Encoding.UTF8.GetString(p));
        // v175: после восстановления каната доставлены ОБА кадра (раньше park-слот
        // молча затирался и mandatory-1 терялся — верификация №3a). Порядок — v188
        // (cc28a19, Wave 3): парк ПЕРЕД приоритетной очередью — запаркованный кадр
        // всегда старше стоящих в очередях (прежняя политика B2/5 «prio раньше парка»
        // отменена; тест её не отражал и падал с v188)
        bool bothSent = WaitFor(() => order.Count >= 2, 10000);
        var sent = order.ToArray();
        Check("after recovery BOTH delivered, parked first (v188 park-before-priority) (got: " + string.Join("|", sent) + ")",
            bothSent && sent.Contains("mandatory-1") && sent.Contains("prio-should-not-pass")
                && sent[0] == "mandatory-1" && sent[1] == "prio-should-not-pass");

        // ---- Т3: StopOutbox завершает blocking-ожидание явным исходом ----
        NetSession.StopOutbox();
        NetSession.PeerSenders[peerSlow] = (k, p) => throw new SnsSendLimitException();
        var waitTask = System.Threading.Tasks.Task.Run(delegate
        {
            try
            {
                NetSession.SendReliableWithRetry(peerSlow, NetSession.FrameKindJson,
                    System.Text.Encoding.UTF8.GetBytes("blocking-1"), blocking: true, context: "T3-blocking");
                return "ok";
            }
            catch (Exception ex)
            {
                return "err:" + ex.Message;
            }
        });
        // даём постановке случиться (blocking-поток ждёт Done); парк-детектор —
        // по счётчику очереди парка (v175), иначе пустая очередь даёт ложное true
        WaitFor(delegate { var box = InvokeGetPeerOutbox(peerSlow); return ParkedCount(box) > 0 || TotalQueued(box) > 0; }, 3000);
        NetSession.StopOutbox();
        bool finished = waitTask.Wait(3000);
        Check("StopOutbox completes blocking wait with explicit error",
            finished && waitTask.Result.StartsWith("err:", StringComparison.Ordinal));

        // ---- Т3b: материализованный позиционный пакет переживает парк без потерь ----
        NetSession.StopOutbox();
        const int peerPos = 9103;
        var capturedPayloads = new System.Collections.Concurrent.ConcurrentQueue<byte[]>();
        // throwing-сендер ДО enqueue: окно с работающим сендером — мгновенная
        // отправка реальным воркером (гонка прежней версии теста)
        NetSession.PeerSenders[peerPos] = (k, p) => throw new SnsSendLimitException();
        var posSlot = NetSession.GetPositionSlot(peerPos);
        NetSession.MergePositionUpdates(posSlot, new[] { 77 }, new[] { "{\"i\":77}" }, 1.0, (byte)1, "\"w\"", false, out long posSeq);
        NetSession.SendReliableWithRetry(peerPos, NetSession.FrameKindPositions, new byte[0],
            blocking: false, context: "T3b-positions#" + posSeq, expectedGeneration: -1, priority: false, positionSeq: posSeq);
        var posBox = InvokeGetPeerOutbox(peerPos);
        bool parkedMaterialized = WaitFor(() => ParkedCount(posBox) > 0, 3000);
        Check("materialized positions packet parks under SNS limit", parkedMaterialized);
        // повтор (после backoff): чиним пир — пакет ДОЛЖЕН уйти с тем же payload,
        // а не быть сброшенным как «пустой тикет»
        NetSession.PeerSenders[peerPos] = (k, p) => capturedPayloads.Enqueue(p);
        bool posDelivered = WaitFor(() => capturedPayloads.Count >= 1, 3000);
        Check("parked MATERIALIZED packet is RE-SENT on retry (not dropped as empty ticket)",
            posDelivered && System.Text.Encoding.UTF8.GetString(capturedPayloads.ToArray()[0]).Contains("\"i\":77"));
        NetSession.PeerSenders.TryRemove(peerPos, out _);

        // ---- Т4: ключ зависимости един (индекс ↔ предпроверка) ----
        var index = new HashSet<string> { DependencyKeys.Of(77, 1, 2, 3) };
        Check("dependency key: track opposite-rotation cell resolves via footprint key",
            DependencyKeys.AllRefsLive(new[]
            {
                new BuildingRefDto { AssetId = 77, X = 1, Y = 2, Z = 3, Rotation = 2 },
            }, index));
        Check("dependency key mismatch (other asset) is detected",
            !DependencyKeys.AllRefsLive(new[]
            {
                new BuildingRefDto { AssetId = 78, X = 1, Y = 2, Z = 3, Rotation = 0 },
            }, index));

        // ---- Т4b: TTL отложенных — граница 300с ----
        Check("deferred TTL: 299s not expired", !DeferredPolicy.ShouldExpire(0f, 299f));
        Check("deferred TTL: 300s expired (honest reject)", DeferredPolicy.ShouldExpire(0f, 300f));
        Check("deferred TTL constant is 300s", Math.Abs(DeferredPolicy.TtlSeconds - 300f) < 0.001f);

        CheckDeferredRules();

        // ---- Т4c: Д1 — чужой отказ НЕ отклоняет свою операцию (nonce+actor-гард, VT205-06) ----
        int savedMyPlayerId = MultiplayerState.MyPlayerId;
        MultiplayerState.MyPlayerId = 7;
        var ownNonceOp = new VoxelTycoonMP.Net.NetMessage { OpSeq = 42, JoinNonce = "my-nonce", ActorPlayerId = 7 };
        var foreignSameSeq = new VoxelTycoonMP.Net.NetMessage { OpSeq = 42, JoinNonce = "other-nonce", ActorPlayerId = 7 };
        var foreignActorSameNonce = new VoxelTycoonMP.Net.NetMessage { OpSeq = 42, JoinNonce = "my-nonce", ActorPlayerId = 8 };
        Check("own op recognized by nonce", GuestConfirmations.IsOwnOp(ownNonceOp, "my-nonce"));
        Check("FOREIGN op with SAME OpSeq is NOT ours (no local reject)",
            !GuestConfirmations.IsOwnOp(foreignSameSeq, "my-nonce"));
        Check("FOREIGN actor with SAME nonce+OpSeq is NOT ours (nonce is public)",
            !GuestConfirmations.IsOwnOp(foreignActorSameNonce, "my-nonce"));
        Check("zero OpSeq never own", !GuestConfirmations.IsOwnOp(
            new VoxelTycoonMP.Net.NetMessage { OpSeq = 0, JoinNonce = "my-nonce" }, "my-nonce"));
        Check("empty local nonce never own", !GuestConfirmations.IsOwnOp(ownNonceOp, ""));
        MultiplayerState.MyPlayerId = savedMyPlayerId;

        // ---- Т4d: Д2 — ротация парковки: застрявшая голова не держит готовый хвост ----
        var parkedOrder = new List<int> { 1, 2, 3, 4, 5 };
        var readyIds = new HashSet<int> { 4, 5 }; // голова (1..3) заблокирована, хвост готов
        var r1 = VoxelTycoonMP.ConveyorSync.RotateParkedOrder(parkedOrder, id => readyIds.Contains(id), 3);
        Check("blocked head moved to END, ready tail NOT starved by head",
            r1.blocked == 3 && parkedOrder[0] == 4 && parkedOrder[1] == 5 && parkedOrder[2] == 1 && parkedOrder[3] == 2 && parkedOrder[4] == 3);
        var r2 = VoxelTycoonMP.ConveyorSync.RotateParkedOrder(parkedOrder, id => readyIds.Contains(id), 3);
        Check("next pass continues at formerly-4th: ready applied, blocked retained",
            r2.applied == 2 && parkedOrder.Count == 3
            && parkedOrder[0] == 2 && parkedOrder[1] == 3 && parkedOrder[2] == 1);
        var r3 = VoxelTycoonMP.ConveyorSync.RotateParkedOrder(parkedOrder, id => true, 10);
        Check("all-ready pass drains order", r3.applied == 3 && parkedOrder.Count == 0);

        // cleanup
        NetSession.PeerSenders.TryRemove(peerSlow, out _);
        NetSession.PeerSenders.TryRemove(peerFast, out _);

        Console.WriteLine("LATENCY: " + _failed + " failures");
        return _failed == 0 ? 0 : 1;
    }

    private static object[] InvokeGetPeerOutbox(int peerKey)
    {
        return typeof(NetSession).GetMethod("GetPeerOutbox",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            .Invoke(null, new object[] { peerKey }) as object[];
    }

    private static int TotalQueued(object[] box)
    {
        int c = 0;
        c += ((System.Collections.Concurrent.ConcurrentQueue<object[]>)box[0]).Count;
        c += ((System.Collections.Concurrent.ConcurrentQueue<object[]>)box[1]).Count;
        return c;
    }

    // v175: парк — ОЧЕРЕДЬ (Queue<object[]>) в box[2]; «запаркован» = Count > 0,
    // а не «слот не null» (пустая очередь после GetPeerOutbox всегда не-null)
    private static int ParkedCount(object[] box)
    {
        return (box[2] as System.Collections.Generic.Queue<object[]>)?.Count ?? 0;
    }

    private static bool WaitFor(Func<bool> condition, int timeoutMs)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                if (condition()) return true;
            }
            catch
            {
            }
            Thread.Sleep(10);
        }
        return condition();
    }

    // разбор ключа, границы повтора, гейт входа и то, что конец сессии забывает отложенное
    private static void CheckDeferredRules()
    {
        Check("dependency key: parses back to the same cell, rotation is not part of it",
            DependencyKeys.TryParse(DependencyKeys.Of(5, -1, 2, 3), out var parsed)
            && parsed.AssetId == 5 && parsed.X == -1 && parsed.Y == 2 && parsed.Z == 3 && parsed.Rotation == 0);
        Check("dependency key: malformed keys are rejected",
            !DependencyKeys.TryParse(null, out _) && !DependencyKeys.TryParse("|1,2,3", out _)
            && !DependencyKeys.TryParse("5|1,2", out _) && !DependencyKeys.TryParse("x|1,2,3", out _)
            && !DependencyKeys.TryParse("5|1,y,3", out _));
        Check("deferred retry: not before the interval, never while blocked or empty",
            !DeferredPolicy.ShouldRunRetry(false, 1, 9.9f, 0f) && DeferredPolicy.ShouldRunRetry(false, 1, 10f, 0f)
            && !DeferredPolicy.ShouldRunRetry(true, 1, 10f, 0f) && !DeferredPolicy.ShouldRunRetry(false, 0, 10f, 0f));

        WorldData.EndSession();
        int accepted = 0;
        for (int i = 0; i < 40; i++)
        {
            if (JoinGateBuffer.TryAdd(88100, "{}"))
            {
                accepted++;
            }
        }
        Check("join gate: at most 32 commands per peer", accepted == 32);
        Check("join gate: buffer is taken once",
            JoinGateBuffer.TryTake(88100, out var taken) && taken.Count == 32 && !JoinGateBuffer.TryTake(88100, out _));

        ResyncDependencies.Expect(new List<string> { "7@1,2,3,1" });
        JoinGateBuffer.TryAdd(88100, "{}");
        Check("resync: expected building is pending", ResyncDependencies.HasPending);
        WorldData.EndSession();
        Check("session end: pending resync and join gate are forgotten",
            !ResyncDependencies.HasPending && !JoinGateBuffer.TryTake(88100, out _));
    }

    private static void Check(string name, bool passed)
    {
        Console.WriteLine((passed ? "PASS " : "FAIL ") + name);
        if (!passed) _failed++;
    }
}
