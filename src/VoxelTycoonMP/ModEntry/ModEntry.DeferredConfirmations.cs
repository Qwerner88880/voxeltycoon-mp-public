using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;
// Клиент: подтверждения хоста, которые пока нельзя применить (нет нужных объектов), — хранение, повтор, истечение.
public partial class ModEntry
{
	private static float _lastDeferredRetry;

	private static bool _deferredPoked;

	private static long _deferredStatReadyApplied;

	private static long _deferredStatSkipped;

	private static long _deferredStatLegacyHandled;

	private static float _deferredMaxPassMs;

	private static float _lastDeferredHealthLogAt;

	// переиспользуемый набор ключей refs-отложек (клиент, только главный поток —
	// заполняется в RetryDeferredConfirmations): прежняя проверка готовности строила
	// полный строковый индекс мира, теперь набор переиспользуется между проходами
	private static readonly HashSet<(int AssetId, int X, int Y, int Z)> _deferredRefKeysScratch = new();

	internal static bool ShouldExpireDeferred(float firstEnqueuedAt, float now)
	{
		return now - firstEnqueuedAt >= DeferredTtlSeconds;
	}

	private static void EnqueueDeferredConfirmation(string json)
	{
		try
		{
			_deferredConfirmWorldIds[json] = MultiplayerState.WorldInstanceId;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ModEntry.EnqueueDeferredConfirmation failed (#5): {ex.Message}");
		}
		try
		{
			_deferredConfirmRefs[json] = MpOpContext.DeferMissingRefs;
		}
		catch (Exception exRefs)
		{
			MpLog.Dbg($"ModEntry.EnqueueDeferredConfirmation failed (#4): {exRefs.Message}");
		}
		try
		{
			_deferredConfirmDepKinds[json] = MpOpContext.DeferDepKinds;
		}
		catch (Exception exKinds)
		{
			MpLog.Dbg($"ModEntry.EnqueueDeferredConfirmation failed (#3): {exKinds.Message}");
		}
		try
		{
			_deferredConfirmDepConnections[json] = MpOpContext.DeferDepConnections;
		}
		catch (Exception exRegistry)
		{
			MpLog.Dbg($"ModEntry.EnqueueDeferredConfirmation failed (#2): {exRegistry.Message}");
		}
		try
		{
			if (!_deferredConfirmFirstAt.ContainsKey(json))
			{
				_deferredConfirmFirstAt[json] = Time.unscaledTime;
			}
		}
		catch (Exception exWorld)
		{
			MpLog.Dbg($"ModEntry.EnqueueDeferredConfirmation failed: {exWorld.Message}");
		}
		if (MpSettings.Data.DependencyWakeups)
		{
			var deferMissingRefs = MpOpContext.DeferMissingRefs;
			if (deferMissingRefs != null && deferMissingRefs.Length != 0)
			{
				_instance?.EnsureDependencyRegistry()?.Register(json, ToDependencyRefs(deferMissingRefs));
				if (_instance?._dependencyRegistry != null)
				{
					MpLog.Info($"DEFERRED registered to dependency registry ({_instance._dependencyRegistry.WaitingCount} waiting)");
				}
				return;
			}
		}
		if (_deferredConfirmations.Count < DeferredCap && json != null)
		{
			_deferredConfirmations.Add(json);
			MpLog.Info($"DEFERRED apply queued ({_deferredConfirmations.Count} pending)");
		}
		else if (json != null)
		{
			// очередь подтверждений полна (DeferredCap): раньше json молча терялся, оставляя
			// записи во всех пяти словарях-сателлитах до конца сессии (RemoveDeferredConfirmState
			// ходит только по списку/реестру), а своя команда узнавала исход лишь по таймауту Scan.
			// Тот же терминальный путь, что и «migration cap»: полная очистка словарей,
			// громкий лог и немедленный запрос исхода у хоста
			ExpireDeferredJson(json, "confirm cap", terminal: true);
			_deferredStatExpired++;
		}
	}

	internal static DependencyRegistry.DependencyRef[] ToDependencyRefs(BuildingRefDto[] refs,
		DependencyRegistry.DepKind[] kinds, int[] connections)
	{
		var deps = new DependencyRegistry.DependencyRef[refs.Length];
		for (int i = 0; i < refs.Length; i++)
		{
			deps[i] = new DependencyRegistry.DependencyRef
			{
				Ref = refs[i],
				Kind = (kinds != null && i < kinds.Length) ? kinds[i] : DependencyRegistry.DepKind.Building,
				ConnectionIndex = (connections != null && i < connections.Length) ? connections[i] : 0
			};
		}
		return deps;
	}

	private static DependencyRegistry.DependencyRef[] ToDependencyRefs(BuildingRefDto[] refs)
	{
		return ToDependencyRefs(refs, MpOpContext.DeferDepKinds, MpOpContext.DeferDepConnections);
	}

	private static void PokeDeferredConfirmations()
	{
		if (_deferredConfirmations.Count != 0)
		{
			_deferredPoked = true;
		}
	}

	internal static bool IsOwnDeferredOp(NetMessage msg, string localNonce)
	{
		// VT205-06: nonce публичен и уходит в broadcast; «моё» подтверждение обязано
		// нести ещё и мой ActorPlayerId (штампуется хостом из потока отправителя).
		return PendingCommands.IsOwnConfirmation(msg, localNonce, MultiplayerState.MyPlayerId);
	}

	// терминальная очистка ВСЕХ клиентских deferred-словарей по json-ключу:
	// раньше мирились только refs/FirstAt — worldIds/DepKinds/DepConnections
	// протекали на каждой завершённой отложке (медленная утечка)
	private static void RemoveDeferredConfirmState(string json)
	{
		_deferredConfirmRefs.Remove(json);
		_deferredConfirmFirstAt.Remove(json);
		_deferredConfirmWorldIds.Remove(json);
		_deferredConfirmDepKinds.Remove(json);
		_deferredConfirmDepConnections.Remove(json);
	}

	// Клиент: повторное применение отложенных подтверждений. Медленный проход раз в 10 с, быстрый
	// (через 0.2 с) — после «пинка», когда могла появиться недостающая зависимость.
	// Бюджет прохода: не больше 8 применений и ~4 мс; остаток переносится на следующий быстрый проход.
	private static void RetryDeferredConfirmations()
	{
		bool deferredPoked = _deferredPoked;
		float minInterval = _deferredPoked ? 0.2f : DeferredRetrySeconds;
		if (_deferredConfirmations.Count == 0 || Time.unscaledTime - _lastDeferredRetry < minInterval)
		{
			return;
		}
		_lastDeferredRetry = Time.unscaledTime;
		_deferredPoked = false;
		float realNow = Time.realtimeSinceStartup;
		if (_instance == null)
		{
			DropDeferredOfUnloadedWorld();
			return;
		}
		DropDeferredOfOtherWorlds();
		string[] snapshot = _deferredConfirmations.ToArray();
		_deferredConfirmations.Clear();
		// Готовность refs-отложек — по набору их собственных ключей, а не по полному
		// индексу мира: прежний BuildLiveDependencyIndex на «пнутой» каденции (0.2 с
		// в разгар стройки — PokeDeferredConfirmations на каждом BuildConfirmed)
		// аллоцировал строку DependencyKeyOf на каждое здание мира пять раз в секунду.
		// Один проход ProbeLiveRefKeys убирает из набора найденные ключи; остаток —
		// «зависимость ещё не жива». Семантика ключей и обработка сбоев — те же, что у
		// LiveBuildingOwners: клетка + Y, без поворота; клетки трека из TakeXzPositions;
		// бросившее здание пропускается, а не роняет обход
		var missingRefKeys = CollectDeferredRefKeys(snapshot);
		if (missingRefKeys != null)
		{
			ProbeLiveRefKeys(missingRefKeys);
		}
		float now = Time.unscaledTime;
		int appliedThisPass = 0;
		float passSeconds = 0f;
		bool budgetExhausted = false;
		HashSet<string> expiredWithoutRefs = null;
		foreach (string json in snapshot)
		{
			NetMessage message = null;
			try
			{
				if (_deferredRecovery.Contains(json))
				{
					continue;
				}
				_deferredConfirmRefs.TryGetValue(json, out var refs);
				bool hasRefs = refs != null && refs.Length != 0;
				if (_deferredConfirmFirstAt.TryGetValue(json, out var firstAt) && ShouldExpireDeferred(firstAt, now))
				{
					ExpireDeferredJson(json, "legacy TTL");
					_deferredStatExpired++;
					// Без refs non-terminal экспирация не оставляет записи ни в реестре, ни
					// в _deferredRecovery (те создаются только вместе с refs), а из списка
					// json уже вышел — сателлитные словари чистим в конце прохода: дубликат
					// этого json дальше в снапшоте должен увидеть свой FirstAt и истечь тем
					// же вердиктом, а не уйти в повторное применение (медленная утечка L-151)
					if (!hasRefs)
					{
						expiredWithoutRefs ??= new HashSet<string>();
						expiredWithoutRefs.Add(json);
					}
					continue;
				}
				// с зависимостями — когда все живы; без них (легаси) — только на медленном
				// 10-с проходе, не на быстрых «пинках»
				bool ready = hasRefs ? RefsNotMissing(refs, missingRefKeys) : !deferredPoked;
				if (!ready)
				{
					if (hasRefs)
					{
						_deferredStatSkipped++;
					}
					_deferredConfirmations.Add(json);
					continue;
				}
				if (appliedThisPass >= DeferredSliceMaxOps || appliedThisPass > 0 && passSeconds >= DeferredSliceBudgetSeconds)
				{
					budgetExhausted = true;
					_deferredConfirmations.Add(json);
					continue;
				}
				message = MpJson.Deserialize<NetMessage>(json);
				if (message == null)
				{
					RemoveDeferredConfirmState(json);
					continue;
				}
				float opStartedAt = Time.realtimeSinceStartup;
				MpOpContext.BeginApply(message);
				try
				{
					_instance.Handle(message);
					float opMs = (Time.realtimeSinceStartup - opStartedAt) * 1000f;
					if (opMs > _deferredMaxOpMs)
					{
						_deferredMaxOpMs = opMs;
					}
					passSeconds += opMs * 0.001f;
					appliedThisPass++;
					SettleRetriedConfirmation(json, message, hasRefs);
				}
				finally
				{
					// контекст актора открывается BeginApply(msg) — и закрывается по контракту
					// EndOp (как ExecuteGatedRetry и реплей OpJournal): без этого следующий
					// немедленный apply (безпараметровый BeginApply() актёра не чистит)
					// наследовал бы протухшие OpSeq/ActorPlayerId/JoinNonce прошлой отложки
					MpOpContext.EndOp();
				}
			}
			catch (Exception exRetry)
			{
				MpLog.Error($"RetryDeferredConfirmations failed: {exRetry.Message}");
				// Возврат в очередь допустим, только пока мир не тронут (упала десериализация).
				// Исключение из Handle/Settle оставляет операцию применённой ЧАСТИЧНО —
				// отката на клиенте нет, повторный проход применил бы её ещё раз. Как и
				// registry.Finish в ProcessDependencyReadyQueue, закрываем запись навсегда:
				// исход своей команды уточняем запросом хосту.
				if (message == null)
				{
					_deferredConfirmations.Add(json);
				}
				else
				{
					RemoveDeferredConfirmState(json);
					if (IsOwnDeferredOp(message, MultiplayerState.ClientJoinNonce))
					{
						PendingCommands.MarkUnknownAndQuery(message.OpSeq);
					}
				}
			}
		}
		// финальная точка истёкших без refs: ни реестр, ни recovery их больше не тронут,
		// сателлитные словари здесь — последний владелец (с refs они принадлежат recovery)
		if (expiredWithoutRefs != null)
		{
			foreach (string expiredJson in expiredWithoutRefs)
			{
				RemoveDeferredConfirmState(expiredJson);
			}
		}
		if (budgetExhausted)
		{
			_deferredPoked = true;
		}
		float passMs = _deferredLastPassMs = (Time.realtimeSinceStartup - realNow) * 1000f;
		if (passMs > _deferredMaxPassMs)
		{
			_deferredMaxPassMs = passMs;
		}
	}

	// Мир выгружен: отложенное применять некуда — всё сбрасывается.
	private static void DropDeferredOfUnloadedWorld()
	{
		if (_deferredConfirmations.Count > 0)
		{
			MpLog.Info($"DEFERRED: world unloaded — dropping {_deferredConfirmations.Count} pending");
		}
		_deferredConfirmations.Clear();
		_deferredConfirmRefs.Clear();
		_deferredConfirmFirstAt.Clear();
		_deferredConfirmDepKinds.Clear();
		_deferredConfirmDepConnections.Clear();
		ResetFleetResyncState();
		_deferredRecovery.Clear();
		try
		{
			_removalJournal = null;
			if (_instance != null)
			{
				_instance._depQueryScheduler = null;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ModEntry.DropDeferredOfUnloadedWorld failed: {ex.Message}");
		}
	}

	private static void DropDeferredOfOtherWorlds()
	{
		string worldInstanceId = MultiplayerState.WorldInstanceId;
		for (int index = _deferredConfirmations.Count - 1; index >= 0; index--)
		{
			if (_deferredConfirmWorldIds.TryGetValue(_deferredConfirmations[index], out var worldId)
				&& !string.Equals(worldId, worldInstanceId, StringComparison.Ordinal))
			{
				MpLog.Info("DEFERRED-CONFIRM: подтверждение прошлого мира сброшено");
				// терминальная очистка всех пяти словарей (раньше здесь оставались
				// DepKinds/DepConnections — та же утечка, что лечит RemoveDeferredConfirmState)
				RemoveDeferredConfirmState(_deferredConfirmations[index]);
				_deferredConfirmations.RemoveAt(index);
			}
		}
	}

	// Ключи (assetId,x,y,z) всех refs-отложек снапшота — поворот в ключ не входит, как
	// и в DependencyKeyOf. Возвращает переиспользуемый буфер (действителен до
	// следующего прохода); null — refs-отложек нет и проход по миру не нужен вовсе
	// (пустой, но не null, набор — у отложки refs непуст по длине, пусть и из одних
	// null-элементов: прежний AnyDeferredHasRefs считал ровно так, а AllRefsLive
	// такую отложку удовлетворял vacuously — паритет сохраняем). Прежняя пара
	// AnyDeferredHasRefs + BuildLiveDependencyIndex стоила полный обход мира со
	// строковым ключом на каждое здание — на каждой «пнутой» каденции 0.2 с
	private static HashSet<(int AssetId, int X, int Y, int Z)> CollectDeferredRefKeys(string[] snapshot)
	{
		_deferredRefKeysScratch.Clear();
		bool anyRefs = false;
		foreach (string json in snapshot)
		{
			if (!_deferredConfirmRefs.TryGetValue(json, out var refs) || refs == null || refs.Length == 0)
			{
				continue;
			}
			anyRefs = true;
			for (int i = 0; i < refs.Length; i++)
			{
				var buildingRef = refs[i];
				if (buildingRef != null)
				{
					_deferredRefKeysScratch.Add((buildingRef.AssetId, buildingRef.X, buildingRef.Y, buildingRef.Z));
				}
			}
		}
		return anyRefs ? _deferredRefKeysScratch : null;
	}

	// один проход по миру убирает из набора ключи, у которых есть живой хозяин: origin
	// здания или клетка трека (та же пара ключей, что строит LiveBuildingOwners).
	// fail-closed паритет BuildLiveDependencyIndex: сбой обхода — ключи остаются
	// «не найдены», отложка подождёт следующий проход
	private static void ProbeLiveRefKeys(HashSet<(int AssetId, int X, int Y, int Z)> keys)
	{
		try
		{
			var buildings = LazyManager<BuildingManager>.Current.GetAll();
			for (int i = 0; i < buildings.Count && keys.Count > 0; i++)
			{
				var building = buildings[i];
				if (building == null || !building.IsBuilt || building.IsDestroyed)
				{
					continue;
				}
				try
				{
					keys.Remove((building.AssetId, building.Position.X, building.Position.Y, building.Position.Z));
					if (building is not Track)
					{
						continue;
					}
					var trackPositions = building.TakeXzPositions();
					try
					{
						for (int j = 0; j < trackPositions.Count; j++)
						{
							keys.Remove((building.AssetId, trackPositions[j].X, building.Position.Y, trackPositions[j].Z));
						}
					}
					finally
					{
						((IDisposable)trackPositions)?.Dispose();
					}
				}
				catch (Exception ex)
				{
					// то же правило, что LiveBuildingOwners: одно бросающее здание не
					// роняет обход — его ключи останутся в наборе, отложка подождёт
					MpLog.Swallowed("ModEntry.ProbeLiveRefKeys: building", ex);
				}
			}
		}
		catch (Exception exProbe)
		{
			MpLog.Error($"ProbeLiveRefKeys failed: {exProbe.Message}");
		}
	}

	// паритет прежнего AllRefsLive(refs, индекс): null-набор или любой ключ из
	// «ненайденных» — отложка не готова (fail-closed)
	private static bool RefsNotMissing(BuildingRefDto[] refs, HashSet<(int AssetId, int X, int Y, int Z)> missing)
	{
		if (missing == null)
		{
			return false;
		}
		for (int i = 0; i < refs.Length; i++)
		{
			var buildingRef = refs[i];
			if (buildingRef != null
				&& missing.Contains((buildingRef.AssetId, buildingRef.X, buildingRef.Y, buildingRef.Z)))
			{
				return false;
			}
		}
		return true;
	}

	// Итог повторного применения: снова отложено — вернуть в очередь; иначе забыть и сообщить
	// очереди своих команд (подтверждена либо исход неизвестен — запросить у хоста).
	private static void SettleRetriedConfirmation(string json, NetMessage netMessage, bool hasRefs)
	{
		if (hasRefs)
		{
			_deferredStatReadyApplied++;
		}
		else
		{
			_deferredStatLegacyHandled++;
		}
		if (MpOpContext.ApplyDeferred)
		{
			// обновляется ВЕСЬ набор, а не только refs: kinds/connections от первого дефера
			// спаривались бы индексно с новыми refs (состав refs меняется между точками
			// дефера — storage до конвейеров, short-circuit), и MarkRecovery получал
			// зависимость с чужим Kind/ConnectionIndex
			_deferredConfirmRefs[json] = MpOpContext.DeferMissingRefs;
			_deferredConfirmDepKinds[json] = MpOpContext.DeferDepKinds;
			_deferredConfirmDepConnections[json] = MpOpContext.DeferDepConnections;
			_deferredConfirmations.Add(json);
			return;
		}
		RemoveDeferredConfirmState(json);
		if (MpOpContext.RejectedThisOp || MpOpContext.PartialApply)
		{
			MpLog.Info($"DEFERRED apply failed locally (legacy): {MpOpContext.RejectReason ?? MpOpContext.PartialReason}");
			if (IsOwnDeferredOp(netMessage, MultiplayerState.ClientJoinNonce))
			{
				PendingCommands.MarkUnknownAndQuery(netMessage.OpSeq);
			}
		}
		else if (IsOwnDeferredOp(netMessage, MultiplayerState.ClientJoinNonce))
		{
			PendingCommands.OnConfirmed(netMessage.OpSeq, netMessage.Type);
		}
	}

	private static void LogDeferredHealth()
	{
		float now = Time.unscaledTime;
		if (now - _lastDeferredHealthLogAt >= 30f)
		{
			_lastDeferredHealthLogAt = now;
			MpLog.Info(
				$"DEFERRED HEALTH: pending={_deferredConfirmations.Count} readyApplied={_deferredStatReadyApplied} "
					+ $"legacyHandled={_deferredStatLegacyHandled} skippedByPrecheck={_deferredStatSkipped} "
					+ $"expired={_deferredStatExpired} lastPassMs={_deferredLastPassMs:0.0} maxPassMs={_deferredMaxPassMs:0.0} "
					+ $"maxOpMs={_deferredMaxOpMs:0.0} poked={_deferredPoked} | registry: "
					+ $"waiting={(_instance?._dependencyRegistry?.WaitingCount).GetValueOrDefault()} "
					+ $"ready={(_instance?._dependencyRegistry?.ReadyCount).GetValueOrDefault()} "
					+ $"wakeups={(_instance?._dependencyRegistry?.Wakeups).GetValueOrDefault()} "
					+ $"resub={(_instance?._dependencyRegistry?.Resubscribed).GetValueOrDefault()} "
					+ $"precheckBlocked={(_instance?._dependencyRegistry?.PrecheckBlocked).GetValueOrDefault()} "
					+ $"cargoWakeByKey={(_instance?._conveyorSync?.ByKeyWakeups).GetValueOrDefault()}");
		}
	}

	/// <summary>смена прав на хосте обязана перепроверить ОЖИДАЮЩЕЕ — иначе
	/// отложенная команда (ждала зависимость) применилась бы уже после отзыва права.
	/// Требуемое право берётся из MessageClassification (единая таблица).
	/// Вызывается из всех точек broadcast PermissionSync на хосте.</summary>
	internal static void RevalidateDeferredAgainstPermissions()
	{
		try
		{
			var net = Net;
			if (net == null || !net.IsActive || !net.IsHost || _deferredCommands.Count == 0)
			{
				return;
			}
			// reasonId детерминирован типом команды: между сбором и разбором списка
			// права синхронно измениться не могут — считаем один раз и несём с командой
			List<(DeferredCommand Cmd, string ReasonId)> rejected = null;
			var snapshot = _deferredCommands.ToArray();
			foreach (var cmd in snapshot)
			{
				string reasonId = PermissionDeniedReasonOf(cmd.Msg.Type);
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
				_deferredCommands.Remove(cmd);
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
