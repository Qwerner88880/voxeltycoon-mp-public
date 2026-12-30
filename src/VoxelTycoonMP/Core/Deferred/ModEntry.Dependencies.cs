using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Движок отложенных операций: очереди подтверждений, зависимости, recovery-тик, экспирация, диагностика.
public partial class ModEntry
{
	private static float _lastDeferredCommandRetry;

	private float _lastDependencySweepAt;

	private static bool _dependencyWakeupsLast = true;

	private static long _deferredStatExpired;

	// Гость: ассета постройки нет — она вычёркивается из ожидаемых ресинком как невосстановимая
	internal static void NoteUnrestorableBuild(NetMessage msg)
	{
		_unrestorableAssets.Add(msg.AssetId);
		string pendingRefKey = $"{msg.AssetId}@{msg.X},{msg.Y},{msg.Z}";
		if (_resyncPendingRefs != null && _resyncPendingRefs.Remove(pendingRefKey))
		{
			_lostResyncObjects.Add($"{pendingRefKey} (asset {msg.AssetId} unavailable)");
			ResolveResyncDependenciesIfSettled();
		}
	}

	private static void ResolveResyncDependenciesIfSettled()
	{
		try
		{
			if (WorldRecovery.ClientApplyBroken && _resyncPendingRefs != null && _resyncPendingRefs.Count == 0)
			{
				WorldRecovery.OnBuildConfirmedSuccess();
				_resyncPendingRefs = null;
				if (_lostResyncObjects.Count > 0)
				{
					NotifyStatic(MpStrings.Get("mp_resync_incomplete",
						$"{_lostResyncObjects.Count} ({string.Join("; ", _lostResyncObjects.ToArray())})"));
					_lostResyncObjects.Clear();
				}
				else
				{
					MpLog.Info("CLIENT-APPLY restored: all dependencies verified");
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ResolveResyncDependenciesIfSettled failed: {ex.Message}");
		}
	}

	private static bool EnqueueDeferredCommand(string json, NetMessage msg, int peerKey)
	{
		return EnqueueDeferredCommand(json, msg, peerKey, Time.unscaledTime);
	}

	internal static bool EnqueueDeferredCommand(string json, NetMessage msg, int peerKey, float queuedAt)
	{
		if (_deferredCommands.Count >= DeferredCap)
		{
			MpLog.Info($"DEFERRED-CMD queue full ({DeferredCap}) — final reject");
			return false;
		}
		// Json и распарсенный Msg живут до TTL/повтора: одного count-cap мало.
		// Двойная цена строки — грубая оценка обеих копий; без повторной сериализации.
		long bytes = NetSession.RetainedJsonCost(json) * 2L;
		long totalBytes = 0;
		long peerBytes = 0;
		int peerCount = 0;
		for (int i = 0; i < _deferredCommands.Count; i++)
		{
			DeferredCommand queued = _deferredCommands[i];
			totalBytes += queued.Bytes;
			if (queued.PeerKey == peerKey)
			{
				peerCount++;
				peerBytes += queued.Bytes;
			}
		}
		if (peerCount >= DeferredCommandPeerCap)
		{
			// false возвращает управление в CompleteHostOperation: он закроет
			// операцию как Rejected и отправит терминальный ack.
			MpLog.Info($"DEFERRED-CMD peer quota full ({peerCount}/{DeferredCommandPeerCap}) — final reject");
			return false;
		}
		if (totalBytes + bytes > DeferredCommandByteLimit || peerBytes + bytes > DeferredCommandPeerByteLimit)
		{
			MpLog.Info($"DEFERRED-CMD byte budget exceeded (total={totalBytes + bytes}, peer={peerBytes + bytes}) — final reject");
			return false;
		}
		_deferredCommands.Add(new DeferredCommand
		{
			Json = json,
			Msg = msg,
			PeerKey = peerKey,
			Hash = OperationStreams.HashOf(json),
			QueuedAt = queuedAt,
			Bytes = bytes
		});
		MpLog.Info($"DEFERRED-CMD queued: {msg.Type} seq={msg.OpSeq} (queue={_deferredCommands.Count})");
		return true;
	}

	internal static bool ShouldRunDeferredRetry(bool commandsBlocked, int pendingCount, float now, float lastRetryAt)
	{
		if (commandsBlocked || pendingCount == 0)
		{
			return false;
		}
		return now - lastRetryAt >= DeferredRetrySeconds;
	}

	internal static bool ShouldRetryDeferredInContext(bool canSubmitCommands, HostPeerPhase? phase)
	{
		return canSubmitCommands && phase == HostPeerPhase.Ready;
	}

	private static void RejectDeferredAtGate(DeferredCommand cmd, string reason)
	{
		_deferredCommands.Remove(cmd);
		OperationStreams.Complete(cmd.PeerKey, cmd.Msg.JoinNonce, cmd.Msg.OpSeq, false, out long worldSeq, 0);
		CommandPipeline.SendAck(Net, cmd.PeerKey, cmd.Msg, NetSession.OpResultCodes.Rejected, worldSeq);
		MpLog.Info($"DEFERRED-GATE: {cmd.Msg.Type} seq={cmd.Msg.OpSeq} rejected ({reason}) — terminal ack sent");
	}

	private void RetryDeferredCommands()
	{
		RetryDeferredCommands(Time.unscaledTime, ExecuteGatedRetryCore);
	}

	internal void RetryDeferredCommands(float now, Action<DeferredCommand> retryCore)
	{
		if (!ShouldRunDeferredRetry(MpTaint.CommandsBlocked, _deferredCommands.Count, now, _lastDeferredCommandRetry))
		{
			return;
		}
		_lastDeferredCommandRetry = now;
		var pending = _deferredCommands.ToArray();
		foreach (var deferred in pending)
		{
			if (now - deferred.QueuedAt > DeferredTtlSeconds)
			{
				_deferredCommands.Remove(deferred);
				if (OperationStreams.IsDeferred(deferred.PeerKey, deferred.Msg.JoinNonce, deferred.Msg.OpSeq))
				{
					OperationStreams.CompleteExpired(deferred.PeerKey, deferred.Msg.JoinNonce, deferred.Msg.OpSeq);
					CommandPipeline.SendAck(Net, deferred.PeerKey, deferred.Msg, NetSession.OpResultCodes.DeferredExpired, OperationStreams.WorldSeq);
					MpLog.Info($"DEFERRED-CMD expired: {deferred.Msg.Type} seq={deferred.Msg.OpSeq} — final ack sent");
				}
			}
			else if (!ShouldRetryDeferredInContext(SessionController.CanSubmitCommands,
				HostPeerRegistry.Find(deferred.PeerKey)?.Phase))
			{
				RejectDeferredAtGate(deferred, "session or peer not ready");
			}
			else if (!OperationStreams.RetryDeferred(deferred.PeerKey,
				deferred.Msg.JoinNonce, deferred.Msg.OpSeq, deferred.Hash))
			{
				_deferredCommands.Remove(deferred);
			}
			else
			{
				ExecuteGatedRetry(deferred, retryCore);
			}
		}
	}

	private static void ExecuteGatedRetry(DeferredCommand cmd, Action<DeferredCommand> retryCore)
	{
		HostCommandGateVerdict gate = CheckHostCommandGate(cmd.Msg);
		if (gate != HostCommandGateVerdict.Allowed)
		{
			RejectDeferredAtGate(cmd, gate == HostCommandGateVerdict.PayloadOverCap ? "payload over cap" : "foreign world");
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

	private void ExecuteGatedRetryCore(DeferredCommand cmd)
	{
		var touched = ObjectVersions.PlannedTouchedOf(cmd.Msg);
		string conflictKey = CommandPipeline.FindVersionMismatch(touched, cmd.Msg);
		if (conflictKey != null)
		{
			MpLog.Info($"GatedRetry version conflict on {conflictKey} — final needs-refresh (seq={cmd.Msg.OpSeq})");
			_deferredCommands.Remove(cmd);
			// контекст открыла обёртка ExecuteGatedRetry — EndOp обязателен; буфер исходящих
			// и журнал мутаций эта ветка не открывала (их Begin — ниже, после return),
			// закрывать здесь нечего — тот же контракт, что в конфликт-ветке BeginHostOperation
			MpOpContext.EndOp();
			OperationStreams.ForgetOp(cmd.PeerKey, cmd.Msg.JoinNonce, cmd.Msg.OpSeq);
			CommandPipeline.SendVersionSync(Net, cmd.PeerKey, touched);
			CommandPipeline.SendAck(Net, cmd.PeerKey, cmd.Msg, NetSession.OpResultCodes.NeedsRefresh, OperationStreams.WorldSeq);
			return;
		}
		MpOpContext.SetPlannedTouched(touched);
		NetSession.BeginOpBuffer();
		MutationJournal.Open();
		bool handledOk = true;
		try
		{
			Handle(cmd.Msg, cmd.PeerKey);
		}
		catch (Exception ex)
		{
			MpLog.Error($"Deferred retry Handle({cmd.Msg.Type}) failed: {ex}");
			handledOk = false;
		}
		var applyResult = MpOpContext.ResolveResult(handledOk);
		if (applyResult == ApplyResult.Deferred)
		{
			NetSession.EndOpBuffer(flush: false, 0);
			MpOpContext.EndOp();
			OperationStreams.Defer(cmd.PeerKey, cmd.Msg.JoinNonce, cmd.Msg.OpSeq);
			// повторная попытка снова отложена: заглушки её попытки откатываются вместе с ней
			VoxelTycoonMP.Patches.TrackBuildSync.DiscardDeferredRebuildJournals();
			MutationJournal.Close();
			return;
		}
		_deferredCommands.Remove(cmd);
		string reasonId = applyResult == ApplyResult.Applied ? null : (MpOpContext.PartialReason ?? MpOpContext.RejectReason);
		var journalActor = MpOpContext.CaptureJournalActor();
		if (applyResult == ApplyResult.Applied)
		{
			MpOpContext.NotePlannedTouchedAsActual();
		}
		MpOpContext.EndOp();
		OperationStreams.Complete(cmd.PeerKey, cmd.Msg.JoinNonce, cmd.Msg.OpSeq, applyResult == ApplyResult.Applied, out var worldSeq,
			RejectReasonCodes.CodeOf(reasonId));
		if (applyResult == ApplyResult.Applied)
		{
			OpJournal.Append(worldSeq, OpJournal.TextOf(cmd.Msg, cmd.Json), journalActor);
			// тот же контракт, что в CompleteHostOperation: заглушки — строго после команды
			VoxelTycoonMP.Patches.TrackBuildSync.FlushDeferredRebuildJournals();
			ObjectVersions.BumpAll(MpOpContext.ActualTouched, cmd.Msg.JoinNonce);
			NetSession.EndOpBuffer(flush: true, worldSeq);
		}
		else
		{
			NetSession.EndOpBuffer(flush: false, 0);
			// отказ отложенной команды: её заглушки в журнал не идут
			VoxelTycoonMP.Patches.TrackBuildSync.DiscardDeferredRebuildJournals();
			if (applyResult == ApplyResult.Failed)
			{
				if (MutationJournal.Rollback())
				{
					MpLog.Info($"DEFERRED-CMD seq={cmd.Msg.OpSeq} rolled back — honest failure");
				}
				else
				{
					MpTaint.Begin($"отложенная операция {cmd.Msg.Type} seq={cmd.Msg.OpSeq} изменила мир и упала, откат не удался");
				}
			}
		}
		MutationJournal.Close();
		CommandPipeline.SendAck(Net, cmd.PeerKey, cmd.Msg,
			applyResult != ApplyResult.Applied ? NetSession.OpResultCodes.Rejected : NetSession.OpResultCodes.Ok, worldSeq, reasonId);
	}

	private DependencyRegistry EnsureDependencyRegistry()
	{
		if (_dependencyRegistry != null)
		{
			return _dependencyRegistry;
		}
		_dependencyRegistry = new DependencyRegistry(IsDependencySatisfied, () => Time.unscaledTime);
		return _dependencyRegistry;
	}

	private static bool IsDependencySatisfied(DependencyRegistry.DependencyRef dep)
	{
		try
		{
			if (dep?.Ref == null)
			{
				return false;
			}
			var building = BuildCapture.FindByRef(dep.Ref);
			if (building == null || !building.IsBuilt || building.IsDestroyed)
			{
				return false;
			}
			if (dep.Kind == DependencyRegistry.DepKind.TrackConnection)
			{
				var track = building as Track;
				if (track == null)
				{
					return false;
				}
				var connection = track.GetConnection(dep.ConnectionIndex);
				return connection != null && TrackSync.IsSaneConnection(connection);
			}
			return true;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModEntry.IsDependencySatisfied", swallowed);
			return false;
		}
	}

	private static void ExpireDeferredJson(string json, string source, bool terminal = false, string playerMessageKey = null)
	{
		try
		{
			NetMessage message = null;
			try
			{
				message = MpJson.Deserialize<NetMessage>(json);
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"ModEntry.ExpireDeferredJson: MpJson.Deserialize failed: {ex.Message}");
			}
			MpLog.Error(
				$"DEFERRED expired ({source}){(message != null ? $" seq={message.OpSeq} {message.Type}" : "")}");
			if (terminal)
			{
				if (IsOwnDeferredOp(message, MultiplayerState.ClientJoinNonce))
				{
					PendingCommands.MarkUnknownAndQuery(message.OpSeq, playerMessageKey);
				}
				else if (playerMessageKey != null)
				{
					NotifyStatic(MpStrings.Get(playerMessageKey));
				}
				_deferredRecovery.Remove(json);
				// полная очистка клиентских deferred-словарей (L-151): раньше здесь
				// чистились только refs/DepKinds/DepConnections — FirstAt/WorldIds утекали
				RemoveDeferredConfirmState(json);
				try
				{
					_instance?.EnsureDependencyRegistry()?.RemoveByJson(json);
					return;
				}
				catch (Exception exRegistry)
				{
					MpLog.Dbg($"ModEntry.ExpireDeferredJson failed near _instance.EnsureDependencyRegistry (#2): {exRegistry.Message}");
					return;
				}
			}
		if (IsOwnDeferredOp(message, MultiplayerState.ClientJoinNonce))
		{
			PendingCommands.MarkUnknownAndQuery(message.OpSeq);
		}
		// чужой nonce (экспирация клиентской отложки на хосте) или нечитаемый json:
		// текст mp_host_silent_seconds — про join-флоу и здесь нерелевантен;
		// достаточно лога «DEFERRED expired» выше
			if (_deferredConfirmRefs.TryGetValue(json, out var confirmRefs) && confirmRefs != null)
			{
				for (int i = 0; i < confirmRefs.Length; i++)
				{
					if (confirmRefs[i] != null)
					{
						BuildingResyncRequests.Request(confirmRefs[i], $"defer expired ({source})");
					}
				}
			}
			try
			{
				if (_deferredConfirmRefs.TryGetValue(json, out var refs) && refs != null && refs.Length != 0)
				{
					// json попадает в _deferredRecovery только вместе с записью реестра:
					// без refs MarkRecovery записи не создаёт, и строка жила бы в сете
					// до выгрузки мира — терминальный путь (Remove выше) недостижим,
					// применять её некому
					_deferredRecovery.Add(json);
					_deferredConfirmDepKinds.TryGetValue(json, out var depKinds);
					_deferredConfirmDepConnections.TryGetValue(json, out var depConnections);
					_instance?.EnsureDependencyRegistry()?.MarkRecovery(json, ToDependencyRefs(refs, depKinds, depConnections));
				}
			}
			catch (Exception exRecovery)
			{
				MpLog.Dbg($"ModEntry.ExpireDeferredJson failed near _instance.EnsureDependencyRegistry: {exRecovery.Message}");
			}
		}
		catch (Exception exExpire)
		{
			MpLog.Error($"ExpireDeferredJson failed: {exExpire.Message}");
		}
	}

	private void ProcessDependencyReadyQueue()
	{
		var registry = _dependencyRegistry;
		if (registry == null)
		{
			return;
		}
		float now = Time.realtimeSinceStartup;
		int applied = 0;
		while (applied < DeferredSliceMaxOps && Time.realtimeSinceStartup - now < DeferredSliceBudgetSeconds)
		{
			var ready = registry.DequeueReady();
			if (ready == null)
			{
				break;
			}
			if (!registry.TryBeginApplying(ready))
			{
				continue;
			}
			float opStartedAt = Time.realtimeSinceStartup;
			try
			{
				var message = MpJson.Deserialize<NetMessage>(ready.Json);
				if (message == null)
				{
					registry.Finish(ready);
					// unreadable json тоже терминален — словари подтверждений чистим (L-151)
					RemoveDeferredConfirmState(ready.Json);
					// запись реестра закрыта навсегда — recovery-маркер уходит вместе с ней
					_deferredRecovery.Remove(ready.Json);
				}
				else
				{
					MpOpContext.BeginApply(message);
					try
					{
						Handle(message);
						float opMs = (Time.realtimeSinceStartup - opStartedAt) * 1000f;
						if (opMs > _deferredMaxOpMs)
						{
							_deferredMaxOpMs = opMs;
						}
						if (MpOpContext.ApplyDeferred)
						{
							registry.DeferredAgain(ready,
								ToDependencyRefs(MpOpContext.DeferMissingRefs ?? Array.Empty<BuildingRefDto>()));
						}
						else
						{
							registry.Finish(ready);
							RemoveDeferredConfirmState(ready.Json);
							// применение recovery-записи тоже закрывает её навсегда: без
							// Remove json переживал бы свою запись в _deferredRecovery
							// до выгрузки мира (тот же класс утечки, что L-151)
							_deferredRecovery.Remove(ready.Json);
							if (MpOpContext.RejectedThisOp || MpOpContext.PartialApply)
							{
								MpLog.Info($"DEFERRED apply failed locally: {MpOpContext.RejectReason ?? MpOpContext.PartialReason}");
								if (MpOpContext.PartialApply)
								{
									// зеркалим прямой путь (FinishClientConfirmation): там PartialApply
									// резолвится в Failed и ломает применение — полуприменённая отложка
									// уже разошла мир с хостом, а хост на уточнение исхода ответит «applied».
									// Чистый Reject мир не трогал — ему ресинк не нужен
									WorldRecovery.BreakClientApply(MpOpContext.PartialReason ?? MpOpContext.RejectReason ?? "apply error");
								}
								if (IsOwnDeferredOp(message, MultiplayerState.ClientJoinNonce))
								{
									PendingCommands.MarkUnknownAndQuery(message.OpSeq);
								}
							}
							else if (IsOwnDeferredOp(message, MultiplayerState.ClientJoinNonce))
							{
								PendingCommands.OnConfirmed(message.OpSeq, message.Type);
							}
						}
					}
					finally
					{
						// закрытие по контракту EndOp (см. RetryDeferredConfirmations):
						// BeginApply(msg) восстановил актёра из сообщения — без EndOp
						// протухший контекст наследуется следующим немедленным apply
						MpOpContext.EndOp();
					}
				}
			}
			catch (Exception ex)
			{
				MpLog.Error($"ProcessDependencyReadyQueue failed: {ex.Message}");
				registry.Finish(ready);
				// catch-путь — та же полная очистка (L-151): раньше только refs/FirstAt
				RemoveDeferredConfirmState(ready.Json);
				// запись закрыта навсегда — recovery-маркер уходит вместе с ней
				_deferredRecovery.Remove(ready.Json);
			}
			applied++;
			if (applied >= DeferredSliceMaxOps || Time.realtimeSinceStartup - now >= DeferredSliceBudgetSeconds)
			{
				break;
			}
		}
	}

	private List<(string key, int id)> LiveBuildingOwners()
	{
		var owners = new List<(string, int)>();
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < buildings.Count; i++)
		{
			var building = buildings[i];
			if (building == null || !building.IsBuilt || building.IsDestroyed)
			{
				continue;
			}
			try
			{
				int id = building.Id;
				owners.Add((DependencyKeyOf(building.AssetId, building.Position.X, building.Position.Y, building.Position.Z), id));
				if (building is not Track)
				{
					continue;
				}
				var trackPositions = building.TakeXzPositions();
				try
				{
					for (int j = 0; j < trackPositions.Count; j++)
					{
						owners.Add((DependencyKeyOf(building.AssetId, trackPositions[j].X, building.Position.Y, trackPositions[j].Z), id));
					}
				}
				finally
				{
					((IDisposable)trackPositions)?.Dispose();
				}
			}
			catch (Exception ex)
			{
				// одно бросающее здание не роняет весь обход: пропуск закроет ближайшая
				// перестройка индекса — раньше это исключение роняло и хостовый ответ
				// DependencyQuery целиком (клиент уходил в таймаут-бэкофф)
				MpLog.Swallowed("ModEntry.LiveBuildingOwners: building", ex);
			}
		}
		return owners;
	}

	private HashSet<string> LiveDependencyKeys()
	{
		var owners = LiveBuildingOwners();
		var keys = new HashSet<string>();
		foreach (var owner in owners)
		{
			keys.Add(owner.key);
		}
		return keys;
	}

	private void DependencyBackgroundSweep()
	{
		var registry = _dependencyRegistry;
		if (registry == null)
		{
			return;
		}
		float now = Time.unscaledTime;
		if (now - _lastDependencySweepAt < DeferredRetrySeconds)
		{
			return;
		}
		_lastDependencySweepAt = now;
		try
		{
			var expired = registry.TakeExpired(DeferredTtlSeconds);
			if (expired != null)
			{
				foreach (string expiredJson in expired)
				{
					ExpireDeferredJson(expiredJson, "registry TTL");
					_deferredStatExpired++;
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"Registry TTL failed: {ex.Message}");
		}
		if (registry.WaitingCount == 0)
		{
			return;
		}
		try
		{
			registry.BackgroundSweep(LiveBuildingOwners());
			List<(string, int, float)> topDelaying = registry.TopDelaying();
			if (topDelaying == null)
			{
				return;
			}
			foreach (var delayed in topDelaying)
			{
				MpLog.Info(
					$"DEFERRED delay: key {delayed.Item1} holds {delayed.Item2} op(s), oldest {(int)delayed.Item3}s");
			}
		}
		catch (Exception exSweep)
		{
			MpLog.Dbg($"DependencyBackgroundSweep failed: {exSweep.Message}");
		}
	}

	private static void MigrateDependencyWakeupsFlagIfNeeded()
	{
		bool dependencyWakeups = MpSettings.Data.DependencyWakeups;
		if (dependencyWakeups == _dependencyWakeupsLast)
		{
			return;
		}
		_dependencyWakeupsLast = dependencyWakeups;
		if (_instance?._dependencyRegistry == null)
		{
			return;
		}
		if (!dependencyWakeups)
		{
			var flushed = _instance._dependencyRegistry.FlushAllToJsonList();
			int migrated = 0;
			int terminalExpired = 0;
			foreach (string flushedJson in flushed)
			{
				// recovery-запись (её json стоит в _deferredRecovery) в legacy-списке не жива:
				// RetryDeferredConfirmations бросает такие json'ы молча (continue без возврата
				// в список), а её драйвер — recovery-тик — выключен вместе с настройкой
				bool recovery = _deferredRecovery.Contains(flushedJson);
				if (!recovery && !_deferredConfirmations.Contains(flushedJson) && _deferredConfirmations.Count < DeferredCap)
				{
					_deferredConfirmations.Add(flushedJson);
					migrated++;
				}
				else
				{
					// terminal: без него записи ушли бы в recovery-путь, а recovery-тик
					// сам гейтится уже выключенным DependencyWakeups — закрытия бы не было
					ExpireDeferredJson(flushedJson, recovery ? "migration recovery" : "migration cap", terminal: true);
					terminalExpired++;
				}
			}
			MpLog.Info($"DEPENDENCY-WAKEUPS disabled: migrated {migrated}, terminal-expired {terminalExpired}");
			return;
		}
		try
		{
			var registry = _instance.EnsureDependencyRegistry();
			for (int index = _deferredConfirmations.Count - 1; index >= 0; index--)
			{
				string json = _deferredConfirmations[index];
				if (_deferredConfirmRefs.TryGetValue(json, out var refs) && refs != null && refs.Length != 0)
				{
					_deferredConfirmDepKinds.TryGetValue(json, out var depKinds);
					_deferredConfirmDepConnections.TryGetValue(json, out var depConnections);
					float firstAt = _deferredConfirmFirstAt.TryGetValue(json, out var storedFirstAt) ? storedFirstAt : Time.unscaledTime;
					registry.RegisterWithFirstAt(json, ToDependencyRefs(refs, depKinds, depConnections), firstAt);
					_deferredConfirmations.RemoveAt(index);
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"Wakeups-on migration failed: {ex.Message}");
		}
		MpLog.Info("DEPENDENCY-WAKEUPS enabled: legacy ops with refs migrated to registry");
	}

	internal static string DependencyKeyOf(int assetId, int x, int y, int z)
	{
		return $"{assetId}|{x},{y},{z}";
	}

	internal static bool AllRefsLive(BuildingRefDto[] refs, HashSet<string> liveIndex)
	{
		foreach (var buildingRef in refs)
		{
			if (buildingRef != null
				&& !liveIndex.Contains(DependencyKeyOf(buildingRef.AssetId, buildingRef.X, buildingRef.Y, buildingRef.Z)))
			{
				return false;
			}
		}
		return true;
	}

	private static bool TryParseDependencyKey(string key, out BuildingRefDto reference)
	{
		reference = null;
		if (string.IsNullOrEmpty(key))
		{
			return false;
		}
		int separator = key.IndexOf('|');
		if (separator <= 0)
		{
			return false;
		}
		if (!int.TryParse(key.Substring(0, separator), out var assetId))
		{
			return false;
		}
		string[] coords = key.Substring(separator + 1).Split(',');
		if (coords.Length != 3
			|| !int.TryParse(coords[0], out var x)
			|| !int.TryParse(coords[1], out var y)
			|| !int.TryParse(coords[2], out var z))
		{
			return false;
		}
		reference = new BuildingRefDto
		{
			AssetId = assetId,
			X = x,
			Y = y,
			Z = z,
			Rotation = 0
		};
		return true;
	}

	// Ref для адресного ресинка по ключу зависимости. Ключ адресует клетку и поворота не
	// содержит (TryParseDependencyKey вернёт Rotation = 0), а хост ищет ресинк-ключи с
	// реальным поворотом здания — повёрнутая зависимость не находилась бы, и recovery-запись
	// опрашивала хоста бесконечно. Исходный поворот хранят refs отложки — тот же источник,
	// что у MarkRecovery и ресинка по TTL-экспирации; когда refs уже нет, фолбэк — парсеный ref.
	private bool TryResolveRecoveryResyncRef(string key, out BuildingRefDto reference)
	{
		if (!TryParseDependencyKey(key, out reference) || reference == null)
		{
			return false;
		}
		var registry = _dependencyRegistry;
		var waiting = registry?.RecoveryJsonsWaitingKey(key);
		if (waiting == null)
		{
			return true;
		}
		for (int i = 0; i < waiting.Count; i++)
		{
			if (!_deferredConfirmRefs.TryGetValue(waiting[i], out var refs) || refs == null)
			{
				continue;
			}
			for (int j = 0; j < refs.Length; j++)
			{
				var depRef = refs[j];
				if (depRef != null && DependencyKeyOf(depRef.AssetId, depRef.X, depRef.Y, depRef.Z) == key)
				{
					reference = depRef;
					return true;
				}
			}
		}
		return true;
	}
}
