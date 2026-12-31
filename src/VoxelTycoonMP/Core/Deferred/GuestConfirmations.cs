using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Гость: подтверждения хоста, которые пока нельзя применить (нет нужных объектов), — хранение, повтор, истечение.
internal static class GuestConfirmations
{
	private sealed class State
	{
		public readonly List<string> Queue = new();

		public readonly Dictionary<string, string> WorldIds = new();

		public readonly Dictionary<string, BuildingRefDto[]> Refs = new();

		public readonly Dictionary<string, DependencyRegistry.DepKind[]> DepKinds = new();

		public readonly Dictionary<string, int[]> DepConnections = new();

		public readonly Dictionary<string, float> FirstAt = new();

		// истёкшие по TTL: ждут только ответа хоста о своих зависимостях
		public readonly HashSet<string> Recovery = new();

		// переиспользуемый набор ключей refs-отложек (только главный поток): прежняя проверка
		// готовности строила полный строковый индекс мира
		public readonly HashSet<(int AssetId, int X, int Y, int Z)> RefKeysScratch = new();
	}

	private static readonly SessionData<State> World = new();

	private static List<string> Queue => World.Current.Queue;

	internal static int PendingCount => Queue.Count;

	/// <summary>Refs отложенного json; null — не было.</summary>
	internal static BuildingRefDto[] RefsOf(string json)
	{
		return World.Current.Refs.TryGetValue(json, out var refs) ? refs : null;
	}

	internal static bool IsAwaitingRecovery(string json)
	{
		return World.Current.Recovery.Contains(json);
	}

	internal static void ForgetRecovery(string json)
	{
		World.Current.Recovery.Remove(json);
	}

	internal static void Enqueue(string json)
	{
		try
		{
			World.Current.WorldIds[json] = MultiplayerState.WorldInstanceId;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ModEntry.EnqueueDeferredConfirmation failed (#5): {ex.Message}");
		}
		try
		{
			World.Current.Refs[json] = MpOpContext.DeferMissingRefs;
		}
		catch (Exception exRefs)
		{
			MpLog.Dbg($"ModEntry.EnqueueDeferredConfirmation failed (#4): {exRefs.Message}");
		}
		try
		{
			World.Current.DepKinds[json] = MpOpContext.DeferDepKinds;
		}
		catch (Exception exKinds)
		{
			MpLog.Dbg($"ModEntry.EnqueueDeferredConfirmation failed (#3): {exKinds.Message}");
		}
		try
		{
			World.Current.DepConnections[json] = MpOpContext.DeferDepConnections;
		}
		catch (Exception exRegistry)
		{
			MpLog.Dbg($"ModEntry.EnqueueDeferredConfirmation failed (#2): {exRegistry.Message}");
		}
		try
		{
			if (!World.Current.FirstAt.ContainsKey(json))
			{
				World.Current.FirstAt[json] = Time.unscaledTime;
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
				ModEntry.DependencyWaits?.EnsureRegistry()?.Register(json, ToCurrentRefs(deferMissingRefs));
				if (ModEntry.DependencyWaits?.Registry != null)
				{
					MpLog.Info($"DEFERRED registered to dependency registry ({ModEntry.DependencyWaits.Registry.WaitingCount} waiting)");
				}
				return;
			}
		}
		if (Queue.Count < DeferredPolicy.Cap && json != null)
		{
			Queue.Add(json);
			MpLog.Info($"DEFERRED apply queued ({Queue.Count} pending)");
		}
		else if (json != null)
		{
			// очередь подтверждений полна (DeferredPolicy.Cap): раньше json молча терялся, оставляя
			// записи во всех пяти словарях-сателлитах до конца сессии (Forget
			// ходит только по списку/реестру), а своя команда узнавала исход лишь по таймауту Scan.
			// Тот же терминальный путь, что и «migration cap»: полная очистка словарей,
			// громкий лог и немедленный запрос исхода у хоста
			Expire(json, "confirm cap", terminal: true);
			DeferredStats.Current.Expired++;
		}
	}

	// виды и коннекторы — из контекста применения, только что отложившего операцию
	internal static DependencyRegistry.DependencyRef[] ToCurrentRefs(BuildingRefDto[] refs)
	{
		return DependencyKeys.ToRefs(refs, MpOpContext.DeferDepKinds, MpOpContext.DeferDepConnections);
	}

	internal static void Poke()
	{
		if (Queue.Count != 0)
		{
			DeferredStats.Current.Poked = true;
		}
	}

	internal static bool IsOwnOp(NetMessage msg, string localNonce)
	{
		// VT205-06: nonce публичен и уходит в broadcast; «моё» подтверждение обязано
		// нести ещё и мой ActorPlayerId (штампуется хостом из потока отправителя).
		return PendingCommands.IsOwnConfirmation(msg, localNonce, MultiplayerState.MyPlayerId);
	}

	internal static void Expire(string json, string source, bool terminal = false, string playerMessageKey = null)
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
				if (IsOwnOp(message, MultiplayerState.ClientJoinNonce))
				{
					PendingCommands.MarkUnknownAndQuery(message.OpSeq, playerMessageKey);
				}
				else if (playerMessageKey != null)
				{
					MpToasts.Show(MpStrings.Get(playerMessageKey));
				}
				World.Current.Recovery.Remove(json);
				// полная очистка клиентских deferred-словарей (L-151): раньше здесь
				// чистились только refs/DepKinds/DepConnections — FirstAt/WorldIds утекали
				Forget(json);
				try
				{
					ModEntry.DependencyWaits?.EnsureRegistry()?.RemoveByJson(json);
					return;
				}
				catch (Exception exRegistry)
				{
					MpLog.Dbg($"ModEntry.ExpireDeferredJson failed near _instance.EnsureDependencyRegistry (#2): {exRegistry.Message}");
					return;
				}
			}
		if (IsOwnOp(message, MultiplayerState.ClientJoinNonce))
		{
			PendingCommands.MarkUnknownAndQuery(message.OpSeq);
		}
		// чужой nonce (экспирация клиентской отложки на хосте) или нечитаемый json:
		// текст mp_host_silent_seconds — про join-флоу и здесь нерелевантен;
		// достаточно лога «DEFERRED expired» выше
			if (World.Current.Refs.TryGetValue(json, out var confirmRefs) && confirmRefs != null)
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
				if (World.Current.Refs.TryGetValue(json, out var refs) && refs != null && refs.Length != 0)
				{
					// json попадает в World.Current.Recovery только вместе с записью реестра:
					// без refs MarkRecovery записи не создаёт, и строка жила бы в сете
					// до выгрузки мира — терминальный путь (Remove выше) недостижим,
					// применять её некому
					World.Current.Recovery.Add(json);
					World.Current.DepKinds.TryGetValue(json, out var depKinds);
					World.Current.DepConnections.TryGetValue(json, out var depConnections);
					ModEntry.DependencyWaits?.EnsureRegistry()?.MarkRecovery(json, DependencyKeys.ToRefs(refs, depKinds, depConnections));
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

	// терминальная очистка ВСЕХ клиентских deferred-словарей по json-ключу:
	// раньше мирились только refs/FirstAt — worldIds/DepKinds/DepConnections
	// протекали на каждой завершённой отложке (медленная утечка)
	internal static void Forget(string json)
	{
		World.Current.Refs.Remove(json);
		World.Current.FirstAt.Remove(json);
		World.Current.WorldIds.Remove(json);
		World.Current.DepKinds.Remove(json);
		World.Current.DepConnections.Remove(json);
	}

	// Клиент: повторное применение отложенных подтверждений. Медленный проход раз в 10 с, быстрый
	// (через 0.2 с) — после «пинка», когда могла появиться недостающая зависимость.
	// Бюджет прохода: не больше 8 применений и ~4 мс; остаток переносится на следующий быстрый проход.
	internal static void RetryDue(ref float lastRetryAt)
	{
		bool deferredPoked = DeferredStats.Current.Poked;
		float minInterval = DeferredStats.Current.Poked ? 0.2f : DeferredPolicy.RetrySeconds;
		if (Queue.Count == 0 || Time.unscaledTime - lastRetryAt < minInterval)
		{
			return;
		}
		lastRetryAt = Time.unscaledTime;
		DeferredStats.Current.Poked = false;
		float realNow = Time.realtimeSinceStartup;
		if (!SessionContext.IsRunning)
		{
			DropOfUnloadedWorld();
			return;
		}
		DropOfOtherWorlds();
		string[] snapshot = Queue.ToArray();
		Queue.Clear();
		// Готовность refs-отложек — по набору их собственных ключей, а не по полному
		// индексу мира: прежний BuildLiveDependencyIndex на «пнутой» каденции (0.2 с
		// в разгар стройки — PokeDeferredConfirmations на каждом BuildConfirmed)
		// аллоцировал строку DependencyKeys.Of на каждое здание мира пять раз в секунду.
		// Один проход ProbeLiveRefKeys убирает из набора найденные ключи; остаток —
		// «зависимость ещё не жива». Семантика ключей и обработка сбоев — те же, что у
		// LiveBuildings.Owners: клетка + Y, без поворота; клетки трека из TakeXzPositions;
		// бросившее здание пропускается, а не роняет обход
		var missingRefKeys = CollectRefKeys(snapshot);
		if (missingRefKeys != null)
		{
			LiveBuildings.RemoveLive(missingRefKeys);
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
				if (World.Current.Recovery.Contains(json))
				{
					continue;
				}
				World.Current.Refs.TryGetValue(json, out var refs);
				bool hasRefs = refs != null && refs.Length != 0;
				if (World.Current.FirstAt.TryGetValue(json, out var firstAt) && DeferredPolicy.ShouldExpire(firstAt, now))
				{
					Expire(json, "legacy TTL");
					DeferredStats.Current.Expired++;
					// Без refs non-terminal экспирация не оставляет записи ни в реестре, ни
					// в World.Current.Recovery (те создаются только вместе с refs), а из списка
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
						DeferredStats.Current.Skipped++;
					}
					Queue.Add(json);
					continue;
				}
				if (appliedThisPass >= DeferredPolicy.SliceMaxOps || appliedThisPass > 0 && passSeconds >= DeferredPolicy.SliceBudgetSeconds)
				{
					budgetExhausted = true;
					Queue.Add(json);
					continue;
				}
				message = MpJson.Deserialize<NetMessage>(json);
				if (message == null)
				{
					Forget(json);
					continue;
				}
				float opStartedAt = Time.realtimeSinceStartup;
				MpOpContext.BeginApply(message);
				try
				{
					ModEntry.ReplayDeferred(message);
					float opMs = (Time.realtimeSinceStartup - opStartedAt) * 1000f;
					if (opMs > DeferredStats.Current.MaxOpMs)
					{
						DeferredStats.Current.MaxOpMs = opMs;
					}
					passSeconds += opMs * 0.001f;
					appliedThisPass++;
					Settle(json, message, hasRefs);
				}
				finally
				{
					// контекст актора открывается BeginApply(msg) — и закрывается по контракту
					// EndOp (как HostDeferredCommands и реплей OpJournal): без этого следующий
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
				// registry.Finish в DependencyWaits.ProcessReady, закрываем запись навсегда:
				// исход своей команды уточняем запросом хосту.
				if (message == null)
				{
					Queue.Add(json);
				}
				else
				{
					Forget(json);
					if (IsOwnOp(message, MultiplayerState.ClientJoinNonce))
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
				Forget(expiredJson);
			}
		}
		if (budgetExhausted)
		{
			DeferredStats.Current.Poked = true;
		}
		float passMs = DeferredStats.Current.LastPassMs = (Time.realtimeSinceStartup - realNow) * 1000f;
		if (passMs > DeferredStats.Current.MaxPassMs)
		{
			DeferredStats.Current.MaxPassMs = passMs;
		}
	}

	// Мир выгружен: отложенное применять некуда — всё сбрасывается.
	private static void DropOfUnloadedWorld()
	{
		if (Queue.Count > 0)
		{
			MpLog.Info($"DEFERRED: world unloaded — dropping {Queue.Count} pending");
		}
		Queue.Clear();
		World.Current.Refs.Clear();
		World.Current.FirstAt.Clear();
		World.Current.DepKinds.Clear();
		World.Current.DepConnections.Clear();
		ModEntry.ResetWorldSync();
		World.Current.Recovery.Clear();
		try
		{
			HostDependencyAnswers.ForgetRemovals();
			ModEntry.DependencyWaits?.DropScheduler();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ModEntry.DropDeferredOfUnloadedWorld failed: {ex.Message}");
		}
	}

	private static void DropOfOtherWorlds()
	{
		string worldInstanceId = MultiplayerState.WorldInstanceId;
		for (int index = Queue.Count - 1; index >= 0; index--)
		{
			if (World.Current.WorldIds.TryGetValue(Queue[index], out var worldId)
				&& !string.Equals(worldId, worldInstanceId, StringComparison.Ordinal))
			{
				MpLog.Info("DEFERRED-CONFIRM: подтверждение прошлого мира сброшено");
				// терминальная очистка всех пяти словарей (раньше здесь оставались
				// DepKinds/DepConnections — та же утечка, что лечит Forget)
				Forget(Queue[index]);
				Queue.RemoveAt(index);
			}
		}
	}

	// Ключи (assetId,x,y,z) всех refs-отложек снапшота — поворот в ключ не входит, как
	// и в DependencyKeys.Of. Возвращает переиспользуемый буфер (действителен до
	// следующего прохода); null — refs-отложек нет и проход по миру не нужен вовсе
	// (пустой, но не null, набор — у отложки refs непуст по длине, пусть и из одних
	// null-элементов: прежний AnyDeferredHasRefs считал ровно так, а AllRefsLive
	// такую отложку удовлетворял vacuously — паритет сохраняем). Прежняя пара
	// AnyDeferredHasRefs + BuildLiveDependencyIndex стоила полный обход мира со
	// строковым ключом на каждое здание — на каждой «пнутой» каденции 0.2 с
	private static HashSet<(int AssetId, int X, int Y, int Z)> CollectRefKeys(string[] snapshot)
	{
		World.Current.RefKeysScratch.Clear();
		bool anyRefs = false;
		foreach (string json in snapshot)
		{
			if (!World.Current.Refs.TryGetValue(json, out var refs) || refs == null || refs.Length == 0)
			{
				continue;
			}
			anyRefs = true;
			for (int i = 0; i < refs.Length; i++)
			{
				var buildingRef = refs[i];
				if (buildingRef != null)
				{
					World.Current.RefKeysScratch.Add((buildingRef.AssetId, buildingRef.X, buildingRef.Y, buildingRef.Z));
				}
			}
		}
		return anyRefs ? World.Current.RefKeysScratch : null;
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
	private static void Settle(string json, NetMessage netMessage, bool hasRefs)
	{
		if (hasRefs)
		{
			DeferredStats.Current.ReadyApplied++;
		}
		else
		{
			DeferredStats.Current.LegacyHandled++;
		}
		if (MpOpContext.ApplyDeferred)
		{
			// обновляется ВЕСЬ набор, а не только refs: kinds/connections от первого дефера
			// спаривались бы индексно с новыми refs (состав refs меняется между точками
			// дефера — storage до конвейеров, short-circuit), и MarkRecovery получал
			// зависимость с чужим Kind/ConnectionIndex
			World.Current.Refs[json] = MpOpContext.DeferMissingRefs;
			World.Current.DepKinds[json] = MpOpContext.DeferDepKinds;
			World.Current.DepConnections[json] = MpOpContext.DeferDepConnections;
			Queue.Add(json);
			return;
		}
		Forget(json);
		if (MpOpContext.RejectedThisOp || MpOpContext.PartialApply)
		{
			MpLog.Info($"DEFERRED apply failed locally (legacy): {MpOpContext.RejectReason ?? MpOpContext.PartialReason}");
			if (IsOwnOp(netMessage, MultiplayerState.ClientJoinNonce))
			{
				PendingCommands.MarkUnknownAndQuery(netMessage.OpSeq);
			}
		}
		else if (IsOwnOp(netMessage, MultiplayerState.ClientJoinNonce))
		{
			PendingCommands.OnConfirmed(netMessage.OpSeq, netMessage.Type);
		}
	}

	internal static void LogHealth(ref float lastLoggedAt)
	{
		float now = Time.unscaledTime;
		if (now - lastLoggedAt >= 30f)
		{
			lastLoggedAt = now;
			MpLog.Info(
				$"DEFERRED HEALTH: pending={Queue.Count} readyApplied={DeferredStats.Current.ReadyApplied} "
					+ $"legacyHandled={DeferredStats.Current.LegacyHandled} skippedByPrecheck={DeferredStats.Current.Skipped} "
					+ $"expired={DeferredStats.Current.Expired} lastPassMs={DeferredStats.Current.LastPassMs:0.0} maxPassMs={DeferredStats.Current.MaxPassMs:0.0} "
					+ $"maxOpMs={DeferredStats.Current.MaxOpMs:0.0} poked={DeferredStats.Current.Poked} | registry: "
					+ $"waiting={(ModEntry.DependencyWaits?.Registry?.WaitingCount).GetValueOrDefault()} "
					+ $"ready={(ModEntry.DependencyWaits?.Registry?.ReadyCount).GetValueOrDefault()} "
					+ $"wakeups={(ModEntry.DependencyWaits?.Registry?.Wakeups).GetValueOrDefault()} "
					+ $"resub={(ModEntry.DependencyWaits?.Registry?.Resubscribed).GetValueOrDefault()} "
					+ $"precheckBlocked={(ModEntry.DependencyWaits?.Registry?.PrecheckBlocked).GetValueOrDefault()} "
					+ $"cargoWakeByKey={(ModEntry.Conveyor?.ByKeyWakeups).GetValueOrDefault()}");
		}
	}

	// настройка «пробуждения по зависимостям» выключена: записи реестра возвращаются в список
	internal static bool TryRequeue(string json)
	{
		if (Queue.Contains(json) || Queue.Count >= DeferredPolicy.Cap)
		{
			return false;
		}
		Queue.Add(json);
		return true;
	}

	// настройка включена обратно: отложки с refs переезжают из списка в реестр
	internal static void MoveToRegistry(DependencyRegistry registry)
	{
		for (int index = Queue.Count - 1; index >= 0; index--)
		{
			string json = Queue[index];
			if (World.Current.Refs.TryGetValue(json, out var refs) && refs != null && refs.Length != 0)
			{
				World.Current.DepKinds.TryGetValue(json, out var depKinds);
				World.Current.DepConnections.TryGetValue(json, out var depConnections);
				float firstAt = World.Current.FirstAt.TryGetValue(json, out var storedFirstAt) ? storedFirstAt : Time.unscaledTime;
				registry.RegisterWithFirstAt(json, DependencyKeys.ToRefs(refs, depKinds, depConnections), firstAt);
				Queue.RemoveAt(index);
			}
		}
	}
}
