using System;
using System.Collections.Generic;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Команда гостя, которую хост пока не может выполнить: разобранное сообщение и всё для повтора.
internal sealed class DeferredCommand
{
	public string Json;

	public NetMessage Msg;

	public int PeerKey;

	public string Hash;

	public float QueuedAt;

	public long Bytes;
}

// Хост: очередь отложенных команд гостей — квоты, повтор, истечение, отзыв прав.
internal static class HostDeferredCommands
{
	private sealed class State
	{
		public readonly List<DeferredCommand> Queue = new();
	}

	private static readonly SessionData<State> World = new();

	internal static List<DeferredCommand> Queue => World.Current.Queue;

	internal static bool Enqueue(string json, NetMessage msg, int peerKey, float queuedAt)
	{
		if (Queue.Count >= DeferredPolicy.Cap)
		{
			MpLog.Info($"DEFERRED-CMD queue full ({DeferredPolicy.Cap}) — final reject");
			return false;
		}
		// Json и распарсенный Msg живут до TTL/повтора: одного count-cap мало.
		// Двойная цена строки — грубая оценка обеих копий; без повторной сериализации.
		long bytes = NetSession.RetainedJsonCost(json) * 2L;
		long totalBytes = 0;
		long peerBytes = 0;
		int peerCount = 0;
		for (int i = 0; i < Queue.Count; i++)
		{
			DeferredCommand queued = Queue[i];
			totalBytes += queued.Bytes;
			if (queued.PeerKey == peerKey)
			{
				peerCount++;
				peerBytes += queued.Bytes;
			}
		}
		if (peerCount >= DeferredPolicy.CommandPeerCap)
		{
			// false возвращает управление в CompleteHostOperation: он закроет
			// операцию как Rejected и отправит терминальный ack.
			MpLog.Info($"DEFERRED-CMD peer quota full ({peerCount}/{DeferredPolicy.CommandPeerCap}) — final reject");
			return false;
		}
		if (totalBytes + bytes > DeferredPolicy.CommandByteLimit || peerBytes + bytes > DeferredPolicy.CommandPeerByteLimit)
		{
			MpLog.Info($"DEFERRED-CMD byte budget exceeded (total={totalBytes + bytes}, peer={peerBytes + bytes}) — final reject");
			return false;
		}
		Queue.Add(new DeferredCommand
		{
			Json = json,
			Msg = msg,
			PeerKey = peerKey,
			Hash = OperationStreams.HashOf(json),
			QueuedAt = queuedAt,
			Bytes = bytes
		});
		MpLog.Info($"DEFERRED-CMD queued: {msg.Type} seq={msg.OpSeq} (queue={Queue.Count})");
		return true;
	}

	private static void RejectAtGate(DeferredCommand cmd, string reason)
	{
		Queue.Remove(cmd);
		OperationStreams.Complete(cmd.PeerKey, cmd.Msg.JoinNonce, cmd.Msg.OpSeq, false, out long worldSeq, 0);
		CommandPipeline.SendAck(SessionContext.Net, cmd.PeerKey, cmd.Msg, NetSession.OpResultCodes.Rejected, worldSeq);
		MpLog.Info($"DEFERRED-GATE: {cmd.Msg.Type} seq={cmd.Msg.OpSeq} rejected ({reason}) — terminal ack sent");
	}

	// Гость переподключился, пока команда ждала: поток команд уже у нового подключения. По старому номеру хост не мог
	// ни выполнить, ни закрыть её — повторы гостя вечно получали «ещё выполняется», и ответа не приходило
	private static void FollowReconnect(DeferredCommand cmd)
	{
		cmd.PeerKey = OperationStreams.PeerOf(cmd.Msg.JoinNonce, cmd.PeerKey);
	}

	/// <summary>Гость вошёл заново: он скачивает мир, и команды прежнего входа больше не его. Ждущие отменяются сразу —
	/// выполнить их нельзя, а ответ гость отбросит. О брошенных командах ему говорит PendingCommands.Abandon.</summary>
	internal static void CancelLeftBehind()
	{
		foreach (var cmd in Queue.ToArray())
		{
			if (!OperationStreams.HasStream(cmd.Msg.JoinNonce))
			{
				Queue.Remove(cmd);
				MpLog.Info($"DEFERRED-CMD cancelled: {cmd.Msg.Type} seq={cmd.Msg.OpSeq} of peer {cmd.PeerKey} — its guest joined anew");
			}
		}
	}

	internal static void Retry(float now, ref float lastRetryAt, Action<DeferredCommand> retryCore)
	{
		if (!DeferredPolicy.ShouldRunRetry(MpTaint.CommandsBlocked, Queue.Count, now, lastRetryAt))
		{
			return;
		}
		lastRetryAt = now;
		var pending = Queue.ToArray();
		foreach (var deferred in pending)
		{
			FollowReconnect(deferred);
			if (now - deferred.QueuedAt > DeferredPolicy.TtlSeconds)
			{
				Queue.Remove(deferred);
				if (OperationStreams.IsDeferred(deferred.PeerKey, deferred.Msg.JoinNonce, deferred.Msg.OpSeq))
				{
					OperationStreams.CompleteExpired(deferred.PeerKey, deferred.Msg.JoinNonce, deferred.Msg.OpSeq);
					CommandPipeline.SendAck(SessionContext.Net, deferred.PeerKey, deferred.Msg, NetSession.OpResultCodes.DeferredExpired, OperationStreams.WorldSeq);
					MpLog.Info($"DEFERRED-CMD expired: {deferred.Msg.Type} seq={deferred.Msg.OpSeq} — final ack sent");
				}
			}
			else if (!DeferredPolicy.ShouldRetryInContext(SessionController.CanSubmitCommands,
				HostPeerRegistry.Find(deferred.PeerKey)?.Phase))
			{
				RejectAtGate(deferred, "session or peer not ready");
			}
			else if (!OperationStreams.RetryDeferred(deferred.PeerKey,
				deferred.Msg.JoinNonce, deferred.Msg.OpSeq, deferred.Hash))
			{
				Queue.Remove(deferred);
			}
			else
			{
				ExecuteGatedRetry(deferred, retryCore);
			}
		}
	}

	private static void ExecuteGatedRetry(DeferredCommand cmd, Action<DeferredCommand> retryCore)
	{
		HostCommandGateVerdict gate = ModEntry.CheckHostCommandGate(cmd.Msg);
		if (gate != HostCommandGateVerdict.Allowed)
		{
			RejectAtGate(cmd, gate == HostCommandGateVerdict.PayloadOverCap ? "payload over cap" : "foreign world");
			return;
		}
		long assignedWorldSeq = 0;
		MpOpContext.BeginOp(cmd.Msg.OpSeq, cmd.PeerKey, OperationStreams.PlayerIdOf(cmd.PeerKey), cmd.Msg.JoinNonce, assignedWorldSeq);
		try
		{
			retryCore(cmd);
		}
		finally
		{
			MpOpContext.EndOp();
		}
	}

	internal static void RetryCore(DeferredCommand cmd)
	{
		var touched = ObjectVersions.PlannedTouchedOf(cmd.Msg);
		string conflictKey = CommandPipeline.FindVersionMismatch(touched, cmd.Msg);
		if (conflictKey != null)
		{
			MpLog.Info($"GatedRetry version conflict on {conflictKey} — final needs-refresh (seq={cmd.Msg.OpSeq})");
			Queue.Remove(cmd);
			// контекст открыла обёртка ExecuteGatedRetry — EndOp обязателен; буфер исходящих
			// и журнал мутаций эта ветка не открывала (их Begin — ниже, после return),
			// закрывать здесь нечего — тот же контракт, что в конфликт-ветке BeginHostOperation
			MpOpContext.EndOp();
			OperationStreams.ForgetOp(cmd.PeerKey, cmd.Msg.JoinNonce, cmd.Msg.OpSeq);
			CommandPipeline.SendVersionSync(SessionContext.Net, cmd.PeerKey, touched);
			CommandPipeline.SendAck(SessionContext.Net, cmd.PeerKey, cmd.Msg, NetSession.OpResultCodes.NeedsRefresh, OperationStreams.WorldSeq);
			return;
		}
		MpOpContext.SetPlannedTouched(touched);
		NetSession.BeginOpBuffer();
		MutationJournal.Open();
		bool handledOk = true;
		try
		{
			ModEntry.ReplayDeferred(cmd.Msg, cmd.PeerKey);
		}
		catch (Exception ex)
		{
			MpLog.Error($"Deferred retry Handle({cmd.Msg.Type}) failed: {ex}");
			handledOk = false;
		}
		bool settled = false;
		try
		{
			FinishRetry(cmd, handledOk, ref settled);
		}
		catch (Exception ex)
		{
			AbandonRetry(cmd, settled, ex);
		}
		finally
		{
			MutationJournal.Close();
		}
	}

	// Сбой после применения, та же лестница, что в CompleteHostOperation: без неё мир остался бы изменённым без
	// отката и пометки, а буфер исходящих — открытым.
	private static void AbandonRetry(DeferredCommand cmd, bool settled, Exception error)
	{
		MpLog.Error($"DEFERRED-CMD seq={cmd.Msg.OpSeq} ({cmd.Msg.Type}) post-processing failed: {error}");
		Queue.Remove(cmd);
		NetSession.EndOpBuffer(flush: false, 0);
		MpOpContext.EndOp();
		VoxelTycoonMP.Patches.TrackBuildSync.DiscardDeferredRebuildJournals();
		if (!settled)
		{
			RollBackOrTaint(cmd);
		}
		CommandPipeline.RejectAbandoned(SessionContext.Net, cmd.PeerKey, cmd.Msg);
	}

	private static void RollBackOrTaint(DeferredCommand cmd)
	{
		if (MutationJournal.Rollback())
		{
			MpLog.Info($"DEFERRED-CMD seq={cmd.Msg.OpSeq} rolled back — honest failure");
			CommandPipeline.NotifyRolledBack();
		}
		else
		{
			MpTaint.Begin($"отложенная операция {cmd.Msg.Type} seq={cmd.Msg.OpSeq} изменила мир и упала, откат не удался");
		}
	}

	// settled — судьба мира решена (успех записан, откачено или отложено): аварийный путь её не пересматривает
	private static void FinishRetry(DeferredCommand cmd, bool handledOk, ref bool settled)
	{
		var applyResult = MpOpContext.ResolveResult(handledOk);
		if (applyResult == ApplyResult.Deferred)
		{
			NetSession.EndOpBuffer(flush: false, 0);
			MpOpContext.EndOp();
			OperationStreams.Defer(cmd.PeerKey, cmd.Msg.JoinNonce, cmd.Msg.OpSeq);
			// повторная попытка снова отложена: заглушки её попытки откатываются вместе с ней
			VoxelTycoonMP.Patches.TrackBuildSync.DiscardDeferredRebuildJournals();
			settled = true;
			return;
		}
		Queue.Remove(cmd);
		string reasonId = applyResult == ApplyResult.Applied ? null : (MpOpContext.PartialReason ?? MpOpContext.RejectReason);
		var journalActor = MpOpContext.CaptureJournalActor();
		if (applyResult == ApplyResult.Applied)
		{
			MpOpContext.NotePlannedTouchedAsActual();
		}
		MpOpContext.EndOp();
		string journalText = applyResult == ApplyResult.Applied ? OpJournal.TextOf(cmd.Msg, cmd.Json) : null;
		CommandPipeline.BeforeFinishStep("complete");
		OperationStreams.Complete(cmd.PeerKey, cmd.Msg.JoinNonce, cmd.Msg.OpSeq, applyResult == ApplyResult.Applied, out var worldSeq,
			RejectReasonCodes.CodeOf(reasonId));
		if (applyResult == ApplyResult.Applied)
		{
			settled = true;
			CommandPipeline.AfterCommit("journal", cmd.Msg.OpSeq,
				() => OpJournal.Append(worldSeq, journalText, journalActor), OpJournal.ResetWorld);
			// тот же контракт, что в CompleteHostOperation: заглушки — строго после команды
			VoxelTycoonMP.Patches.TrackBuildSync.FlushDeferredRebuildJournals();
			ObjectVersions.BumpAll(MpOpContext.ActualTouched, cmd.Msg.JoinNonce);
			CommandPipeline.Publish(cmd.Msg.OpSeq, worldSeq);
		}
		else
		{
			settled = applyResult != ApplyResult.Failed;
			NetSession.EndOpBuffer(flush: false, 0);
			// отказ отложенной команды: её заглушки в журнал не идут
			VoxelTycoonMP.Patches.TrackBuildSync.DiscardDeferredRebuildJournals();
			if (applyResult == ApplyResult.Failed)
			{
				settled = true;
				RollBackOrTaint(cmd);
			}
		}
		CommandPipeline.SendAck(SessionContext.Net, cmd.PeerKey, cmd.Msg,
			applyResult != ApplyResult.Applied ? NetSession.OpResultCodes.Rejected : NetSession.OpResultCodes.Ok, worldSeq, reasonId);
	}

	/// <summary>смена прав на хосте обязана перепроверить ОЖИДАЮЩЕЕ — иначе
	/// отложенная команда (ждала зависимость) применилась бы уже после отзыва права.
	/// Требуемое право берётся из MessageClassification (единая таблица).
	/// Вызывается из всех точек broadcast PermissionSync на хосте.</summary>
	/// <summary>смена прав на хосте обязана перепроверить ОЖИДАЮЩЕЕ — иначе
	/// отложенная команда (ждала зависимость) применилась бы уже после отзыва права.
	/// Требуемое право берётся из MessageClassification (единая таблица).
	/// Вызывается из всех точек broadcast PermissionSync на хосте.</summary>
	internal static void Revalidate(Func<MsgType, string> deniedReasonOf)
	{
		try
		{
			var net = SessionContext.Net;
			if (net == null || !net.IsActive || !net.IsHost || Queue.Count == 0)
			{
				return;
			}
			// reasonId детерминирован типом команды: между сбором и разбором списка
			// права синхронно измениться не могут — считаем один раз и несём с командой
			List<(DeferredCommand Cmd, string ReasonId)> rejected = null;
			var snapshot = Queue.ToArray();
			foreach (var cmd in snapshot)
			{
				FollowReconnect(cmd);
				string reasonId = deniedReasonOf(cmd.Msg.Type);
				if (reasonId != null)
				{
					rejected ??= new List<(DeferredCommand, string)>();
					rejected.Add((cmd, reasonId));
				}
			}
			if (rejected == null)
			{
				return;
			}
			foreach (var (cmd, reasonId) in rejected)
			{
				Queue.Remove(cmd);
				if (OperationStreams.IsDeferred(cmd.PeerKey, cmd.Msg.JoinNonce, cmd.Msg.OpSeq))
				{
					OperationStreams.CompleteExpired(cmd.PeerKey, cmd.Msg.JoinNonce, cmd.Msg.OpSeq);
					CommandPipeline.SendAck(net, cmd.PeerKey, cmd.Msg, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq, reasonId);
					MpLog.Info($"PERM-REVALIDATE: отложенная {cmd.Msg.Type} seq={cmd.Msg.OpSeq} отклонена — право отозвано ({reasonId})");
				}
				else
				{
					// IsDeferred=false: запись уже закрыта ретраем (Complete пройден, исход
					// отправлен клиенту своим ack) — второго ack не шлём, а «отклонена» лгала бы
					MpLog.Info($"PERM-REVALIDATE: отложенная {cmd.Msg.Type} seq={cmd.Msg.OpSeq} уже закрыта ретраем — ack не отправлялся ({reasonId})");
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"RevalidateDeferredAgainstPermissions failed: {ex.Message}");
		}
	}
}
