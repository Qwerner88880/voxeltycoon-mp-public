using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Гость: ожидания объектов — реестр зависимостей, его разбор, сверка с хостом. Живёт вместе с ModEntry.
internal sealed class DependencyWaits
{
	private DependencyQueryScheduler _scheduler;

	private float _lastSweepAt;

	/// <summary>null, пока ни одна операция не ждала объект.</summary>
	internal DependencyRegistry Registry { get; private set; }

	// конец сетевой игры: реестр и планировщик остаются, их содержимое забывается
	internal void ResetRegistry()
	{
		Registry?.Reset();
	}

	internal void ResetScheduler()
	{
		_scheduler?.Reset();
	}

	internal void DropScheduler()
	{
		_scheduler = null;
	}

	internal DependencyRegistry EnsureRegistry()
	{
		if (Registry != null)
		{
			return Registry;
		}
		Registry = new DependencyRegistry(LiveBuildings.IsSatisfied, () => Time.unscaledTime);
		return Registry;
	}

	internal void ProcessReady()
	{
		var registry = Registry;
		if (registry == null)
		{
			return;
		}
		float now = Time.realtimeSinceStartup;
		int applied = 0;
		while (applied < DeferredPolicy.SliceMaxOps && Time.realtimeSinceStartup - now < DeferredPolicy.SliceBudgetSeconds)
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
					GuestConfirmations.Forget(ready.Json);
					// запись реестра закрыта навсегда — recovery-маркер уходит вместе с ней
					GuestConfirmations.ForgetRecovery(ready.Json);
				}
				else
				{
					MpOpContext.BeginApply(message);
					try
					{
						ModEntry.ReplayDeferred(message);
						float opMs = (Time.realtimeSinceStartup - opStartedAt) * 1000f;
						if (opMs > DeferredStats.Current.MaxOpMs)
						{
							DeferredStats.Current.MaxOpMs = opMs;
						}
						if (MpOpContext.ApplyDeferred)
						{
							registry.DeferredAgain(ready,
								GuestConfirmations.ToCurrentRefs(MpOpContext.DeferMissingRefs ?? Array.Empty<BuildingRefDto>()));
						}
						else
						{
							registry.Finish(ready);
							GuestConfirmations.Forget(ready.Json);
							// применение recovery-записи тоже закрывает её навсегда: без
							// Remove json переживал бы свою запись в пометках recovery
							// до выгрузки мира (тот же класс утечки, что L-151)
							GuestConfirmations.ForgetRecovery(ready.Json);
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
								if (GuestConfirmations.IsOwnOp(message, MultiplayerState.ClientJoinNonce))
								{
									PendingCommands.MarkUnknownAndQuery(message.OpSeq);
								}
							}
							else if (GuestConfirmations.IsOwnOp(message, MultiplayerState.ClientJoinNonce))
							{
								PendingCommands.OnConfirmed(message.OpSeq, message.Type);
							}
						}
					}
					finally
					{
						// закрытие по контракту EndOp (см. GuestConfirmations.RetryDue):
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
				GuestConfirmations.Forget(ready.Json);
				// запись закрыта навсегда — recovery-маркер уходит вместе с ней
				GuestConfirmations.ForgetRecovery(ready.Json);
			}
			applied++;
			if (applied >= DeferredPolicy.SliceMaxOps || Time.realtimeSinceStartup - now >= DeferredPolicy.SliceBudgetSeconds)
			{
				break;
			}
		}
	}

	internal void Sweep()
	{
		var registry = Registry;
		if (registry == null)
		{
			return;
		}
		float now = Time.unscaledTime;
		if (now - _lastSweepAt < DeferredPolicy.RetrySeconds)
		{
			return;
		}
		_lastSweepAt = now;
		try
		{
			var expired = registry.TakeExpired(DeferredPolicy.TtlSeconds);
			if (expired != null)
			{
				foreach (string expiredJson in expired)
				{
					GuestConfirmations.Expire(expiredJson, "registry TTL");
					DeferredStats.Current.Expired++;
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
			registry.BackgroundSweep(LiveBuildings.Owners());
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

	internal static void ApplyWakeupsSetting(ref bool lastValue)
	{
		bool dependencyWakeups = MpSettings.Data.DependencyWakeups;
		if (dependencyWakeups == lastValue)
		{
			return;
		}
		lastValue = dependencyWakeups;
		var waits = ModEntry.DependencyWaits;
		if (waits?.Registry == null)
		{
			return;
		}
		if (!dependencyWakeups)
		{
			var flushed = waits.Registry.FlushAllToJsonList();
			int migrated = 0;
			int terminalExpired = 0;
			foreach (string flushedJson in flushed)
			{
				// recovery-запись (её json помечен recovery) в legacy-списке не жива:
				// GuestConfirmations.RetryDue бросает такие json'ы молча (continue без возврата
				// в список), а её драйвер — recovery-тик — выключен вместе с настройкой
				bool recovery = GuestConfirmations.IsAwaitingRecovery(flushedJson);
				if (!recovery && GuestConfirmations.TryRequeue(flushedJson))
				{
					migrated++;
				}
				else
				{
					// terminal: без него записи ушли бы в recovery-путь, а recovery-тик
					// сам гейтится уже выключенным DependencyWakeups — закрытия бы не было
					GuestConfirmations.Expire(flushedJson, recovery ? "migration recovery" : "migration cap", terminal: true);
					terminalExpired++;
				}
			}
			MpLog.Info($"DEPENDENCY-WAKEUPS disabled: migrated {migrated}, terminal-expired {terminalExpired}");
			return;
		}
		try
		{
			GuestConfirmations.MoveToRegistry(waits.EnsureRegistry());
		}
		catch (Exception ex)
		{
			MpLog.Error($"Wakeups-on migration failed: {ex.Message}");
		}
		MpLog.Info("DEPENDENCY-WAKEUPS enabled: legacy ops with refs migrated to registry");
	}

	internal void RecoveryTick()
	{
		try
		{
			var net = SessionContext.Net;
			if (net == null || !net.IsActive || net.IsHost || !MpSettings.Data.DependencyWakeups)
			{
				return;
			}
			_scheduler ??= new DependencyQueryScheduler(() => Time.unscaledTime, () => ++ModEntry._resyncRequestSeq, key =>
				{
					if (TryResolveResyncRef(key, out var reference) && reference != null)
					{
						BuildingResyncRequests.Request(reference, "dependency query: exists at host");
					}
				}, OnTerminal, MpLog.Info);
			var waitingKeys = Registry?.RecoveryRemainingKeys();
			_scheduler.TrackWaiting(waitingKeys);
			_scheduler.Tick();
			if (_scheduler.TryBeginQuery(MultiplayerState.ClientWorldInstanceId, out var requestId, out var keys))
			{
				net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.DependencyQuery,
					RequestId = requestId,
					WorldInstanceId = MultiplayerState.ClientWorldInstanceId,
					DependencyKeys = keys
				}));
				MpLog.Info($"DEP-QUERY sent: {keys.Length} key(s), request {requestId}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"DependencyRecoveryTick failed: {ex.Message}");
		}
	}

	internal static void HandleStatus(NetMessage msg)
	{
		try
		{
			ModEntry.DependencyWaits?._scheduler?.HandleStatus(msg.RequestId, msg.WorldInstanceId,
				msg.DependencyKeys, msg.DependencyStatuses, msg.DependencyWorldSeqs);
		}
		catch (Exception ex)
		{
			MpLog.Error($"HandleDependencyStatus failed: {ex.Message}");
		}
	}

	private void OnTerminal(string key, byte status, long worldSeq)
	{
		try
		{
			var registry = Registry;
			if (registry == null)
			{
				return;
			}
			var waiting = registry.RecoveryJsonsWaitingKey(key);
			if (waiting == null)
			{
				return;
			}
			string source = (DependencyKeyStatus)status == DependencyKeyStatus.RemovedByHost ? $"dependency removed by host (worldSeq={worldSeq})" : "dependency ref invalid";
			string playerMessageKey = (DependencyKeyStatus)status == DependencyKeyStatus.RemovedByHost ? "mp_dependency_removed" : "mp_dependency_invalid";
			foreach (string json in waiting)
			{
				GuestConfirmations.Expire(json, source, terminal: true, playerMessageKey);
				DeferredStats.Current.Expired++;
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"OnDependencyTerminal failed: {ex.Message}");
		}
	}

	// Ref для адресного ресинка по ключу зависимости. Ключ адресует клетку и поворота не
	// содержит (DependencyKeys.TryParse вернёт Rotation = 0), а хост ищет ресинк-ключи с
	// реальным поворотом здания — повёрнутая зависимость не находилась бы, и recovery-запись
	// опрашивала хоста бесконечно. Исходный поворот хранят refs отложки — тот же источник,
	// что у MarkRecovery и ресинка по TTL-экспирации; когда refs уже нет, фолбэк — парсеный ref.
	private bool TryResolveResyncRef(string key, out BuildingRefDto reference)
	{
		if (!DependencyKeys.TryParse(key, out reference) || reference == null)
		{
			return false;
		}
		var registry = Registry;
		var waiting = registry?.RecoveryJsonsWaitingKey(key);
		if (waiting == null)
		{
			return true;
		}
		for (int i = 0; i < waiting.Count; i++)
		{
			var refs = GuestConfirmations.RefsOf(waiting[i]);
			if (refs == null)
			{
				continue;
			}
			for (int j = 0; j < refs.Length; j++)
			{
				var depRef = refs[j];
				if (depRef != null && DependencyKeys.Of(depRef.AssetId, depRef.X, depRef.Y, depRef.Z) == key)
				{
					reference = depRef;
					return true;
				}
			}
		}
		return true;
	}
}
