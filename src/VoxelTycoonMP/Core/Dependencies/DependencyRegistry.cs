using System;
using System.Collections.Generic;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Клиент: операции, которым не хватает объектов мира (здание ещё не построено), ждут здесь и будятся, когда объект появился.
public sealed class DependencyRegistry
{
	public enum DepKind
	{
		Building,
		TrackConnection
	}

	public sealed class DependencyRef
	{
		public BuildingRefDto Ref;

		public DepKind Kind;

		public int ConnectionIndex;
	}

	public enum OpState
	{
		WaitingDeps,
		Ready,
		Applying,
		Finished
	}

	public sealed class OpRecord
	{
		public string Json;

		public DependencyRef[] Deps;

		public HashSet<string> Remaining = new();

		// Все ключи, в чьих списках ожидания _waiting лежит запись. Шире Remaining:
		// удовлетворённый ключ выпадает из Remaining, но запись остаётся в списке
		// ожидания, чтобы NotifyKeyGone вернул её в ожидание при сносе ключа.
		// Пополняется в Subscribe и очищается ТОЛЬКО в Unsubscribe — Subscribe без
		// предварительного Unsubscribe (провал предпроверки в TryBeginApplying)
		// дополняет состав, а не заменяет его.
		public HashSet<string> SubscribedKeys = new();

		public OpState State;

		public float FirstAt;

		public bool Recovery;
	}

	private readonly Func<DependencyRef, bool> _satisfied;

	private readonly Func<float> _clock;

	private readonly Dictionary<string, List<OpRecord>> _waiting = new();

	private readonly Dictionary<string, OpRecord> _byJson = new();

	private readonly Dictionary<string, HashSet<int>> _keyOwners = new();

	// LinkedList вместо Queue: RemoveFromReady должен реально убирать запись из очереди,
	// а DequeueReady — извлекать из головы без сдвига всего массива (RemoveAt(0) давал O(n²)
	// при прочистке очереди)
	private readonly LinkedList<OpRecord> _ready = new();

	// переиспользуемые буферы горячего пути: RecoveryRemainingKeys зовётся каждый
	// клиентский кадр, пока висит хоть одна recovery-запись, и не должна аллоцировать
	// в установившемся режиме (зеркалит _waitingScratch у DependencyQueryScheduler)
	private readonly HashSet<string> _recoveryKeysScratch = new();

	private readonly List<string> _recoveryKeysResult = new();

	public long Wakeups;

	public long Resubscribed;

	public long ResubscribeSkipped;

	public long PrecheckBlocked;

	public int WaitingCount => _byJson.Count;

	public int ReadyCount => _ready.Count;

	public DependencyRegistry(Func<DependencyRef, bool> satisfied, Func<float> clock)
	{
		_satisfied = satisfied ?? new Func<DependencyRef, bool>(ThrowSatisfied);
		_clock = clock ?? new Func<float>(DefaultClock);
	}

	private static bool ThrowSatisfied(DependencyRef r)
	{
		throw new InvalidOperationException("satisfier not set");
	}

	private static float DefaultClock()
	{
		return 0f;
	}

	public List<(string key, int ops, float age)> TopDelaying(int max = 3)
	{
		List<(string, int, float)> top = null;
		float now = _clock();
		foreach (var entry in _waiting)
		{
			if (entry.Value.Count == 0)
			{
				continue;
			}
			float firstWaitingAt = float.MaxValue;
			int waitingOps = 0;
			foreach (var op in entry.Value)
			{
				if (op.State != OpState.WaitingDeps)
				{
					// Ready/Finished остатки в списке подписки не «задерживают» ключ
					continue;
				}
				waitingOps++;
				if (op.FirstAt < firstWaitingAt)
				{
					firstWaitingAt = op.FirstAt;
				}
			}
			if (waitingOps == 0)
			{
				continue;
			}
			top ??= new List<(string, int, float)>();
			top.Add((entry.Key, waitingOps, now - firstWaitingAt));
		}
		if (top == null)
		{
			return null;
		}
		top.Sort(((string key, int ops, float age) a, (string key, int ops, float age) b) => b.ops.CompareTo(a.ops));
		if (top.Count > max)
		{
			top.RemoveRange(max, top.Count - max);
		}
		return top;
	}

	public void RegisterWithFirstAt(string json, DependencyRef[] deps, float firstAt)
	{
		if (string.IsNullOrEmpty(json) || deps == null || deps.Length == 0)
		{
			return;
		}
		if (_byJson.TryGetValue(json, out var existing))
		{
			existing.FirstAt = existing.FirstAt > 0f ? existing.FirstAt : firstAt;
			Resubscribe(existing, deps);
			return;
		}
		var record = new OpRecord
		{
			Json = json,
			Deps = deps,
			FirstAt = firstAt
		};
		_byJson[json] = record;
		Subscribe(record);
		if (record.Remaining.Count == 0)
		{
			MarkReady(record);
		}
	}

	public void MarkRecovery(string json, DependencyRef[] deps)
	{
		if (string.IsNullOrEmpty(json))
		{
			return;
		}
		if (_byJson.TryGetValue(json, out var knownRecord))
		{
			knownRecord.Recovery = true;
			if (deps != null && deps.Length != 0)
			{
				Resubscribe(knownRecord, deps);
			}
		}
		else if (deps != null && deps.Length != 0)
		{
			var record = new OpRecord
			{
				Json = json,
				Deps = deps,
				FirstAt = _clock(),
				Recovery = true
			};
			_byJson[json] = record;
			Subscribe(record);
			if (record.Remaining.Count == 0)
			{
				MarkReady(record);
			}
		}
	}

	public void Register(string json, DependencyRef[] deps)
	{
		if (string.IsNullOrEmpty(json) || deps == null || deps.Length == 0)
		{
			return;
		}
		if (_byJson.TryGetValue(json, out var knownRecord))
		{
			Resubscribe(knownRecord, deps);
			return;
		}
		var record = new OpRecord
		{
			Json = json,
			Deps = deps,
			FirstAt = _clock()
		};
		_byJson[json] = record;
		Subscribe(record);
		if (record.Remaining.Count == 0)
		{
			MarkReady(record);
		}
	}

	private void Subscribe(OpRecord rec)
	{
		rec.Remaining.Clear();
		foreach (var dep in rec.Deps)
		{
			if (dep?.Ref != null)
			{
				string dependencyKey = ModEntry.DependencyKeyOf(dep.Ref.AssetId,
					dep.Ref.X, dep.Ref.Y, dep.Ref.Z);
				bool dependencySatisfied;
				try
				{
					dependencySatisfied = _satisfied(dep);
				}
				catch (Exception swallowed)
				{
					MpLog.Swallowed("DependencyRegistry.Subscribe: _satisfied", swallowed);
					dependencySatisfied = false;
				}
				if (!dependencySatisfied)
				{
					rec.Remaining.Add(dependencyKey);
				}
			}
		}
		foreach (string remainingKey in rec.Remaining)
		{
			if (!_waiting.TryGetValue(remainingKey, out var waitingRecords))
			{
				waitingRecords = new List<OpRecord>();
				_waiting[remainingKey] = waitingRecords;
			}
			if (!waitingRecords.Contains(rec))
			{
				waitingRecords.Add(rec);
			}
			// запоминаем весь состав подписки записи — по нему Unsubscribe снимает
			// её со всех ключей за O(deps записи) вместо обхода всех ключей _waiting
			rec.SubscribedKeys.Add(remainingKey);
		}
		if (rec.Remaining.Count == 0 && rec.State == OpState.WaitingDeps)
		{
			MarkReady(rec);
		}
	}

	private void Resubscribe(OpRecord rec, DependencyRef[] freshDeps)
	{
		// Applying/Finished не трогаем: пока идёт применение, записью владеет apply-путь
		// (Finish/DeferredAgain сами переведут состояние) — выдёргивание в WaitingDeps
		// даёт риск повторного применения, а Finished — воскрешение выполненной операции
		if (rec.State is OpState.Applying or OpState.Finished)
		{
			ResubscribeSkipped++;
			return;
		}
		Unsubscribe(rec);
		rec.Deps = freshDeps;
		if (rec.State == OpState.Ready)
		{
			RemoveFromReady(rec);
		}
		rec.State = OpState.WaitingDeps;
		Subscribe(rec);
		Resubscribed++;
		if (rec.Remaining.Count == 0)
		{
			MarkReady(rec);
		}
	}

	private void Unsubscribe(OpRecord rec)
	{
		// снимаем запись только по её ключам: состав подписки хранит сама запись
		// (SubscribedKeys) — O(deps записи) вместо O(всех ключей _waiting)
		foreach (string subscribedKey in rec.SubscribedKeys)
		{
			if (_waiting.TryGetValue(subscribedKey, out var waitingRecords))
			{
				waitingRecords.Remove(rec);
			}
		}
		rec.SubscribedKeys.Clear();
		rec.Remaining.Clear();
	}

	private bool IsKeyLive(string key)
	{
		if (_keyOwners.TryGetValue(key, out var owners))
		{
			return owners.Count > 0;
		}
		return false;
	}

	private void MarkReady(OpRecord rec)
	{
		if (rec.State == OpState.WaitingDeps)
		{
			rec.State = OpState.Ready;
			_ready.AddLast(rec);
		}
	}

	private void RemoveFromReady(OpRecord rec)
	{
		// запись уходит из Ready (например, Resubscribe перед waitFor заново) —
		// раньше была пустая заглушка, и очередь копила мёртвые записи
		_ready.Remove(rec);
	}

	public void NotifyKeyReady(string key, int ownerBuildingId)
	{
		if (string.IsNullOrEmpty(key))
		{
			return;
		}
		if (!_keyOwners.TryGetValue(key, out var owners))
		{
			owners = new HashSet<int>();
			_keyOwners[key] = owners;
		}
		owners.Add(ownerBuildingId);
		if (!_waiting.TryGetValue(key, out var waitingRecords))
		{
			return;
		}
		var opRecords = waitingRecords.ToArray();
		foreach (var record in opRecords)
		{
			if (record.State == OpState.WaitingDeps)
			{
				record.Remaining.Remove(key);
				if (record.Remaining.Count == 0)
				{
					MarkReady(record);
					Wakeups++;
				}
			}
		}
	}

	public void NotifyKeyGone(string key, int ownerBuildingId)
	{
		if (string.IsNullOrEmpty(key))
		{
			return;
		}
		if (_keyOwners.TryGetValue(key, out var owners))
		{
			owners.Remove(ownerBuildingId);
			if (owners.Count > 0)
			{
				return;
			}
		}
		if (!_waiting.TryGetValue(key, out var waitingRecords))
		{
			return;
		}
		var opRecords = waitingRecords.ToArray();
		foreach (var record in opRecords)
		{
			// Applying не трогаем — применением владеет apply-путь. Finished здесь недостижим:
			// Finish/TakeExpired/RemoveByJson, ставя Finished, тут же зовут Unsubscribe,
			// снимающий запись со всех списков ожидания
			if (record.State == OpState.Ready)
			{
				// из _ready УБИРАЕМ (как в Resubscribe): иначе та же запись могла попасть
				// в очередь дважды — ReadyCount завышался и очередь копила мёртвые записи
				RemoveFromReady(record);
				record.State = OpState.WaitingDeps;
			}
			if (record.State == OpState.WaitingDeps)
			{
				record.Remaining.Add(key);
			}
		}
	}

	public OpRecord DequeueReady()
	{
		while (_ready.First != null)
		{
			var record = _ready.First.Value;
			_ready.RemoveFirst();
			if (record.State == OpState.Ready)
			{
				return record;
			}
		}
		return null;
	}

	public bool TryBeginApplying(OpRecord rec)
	{
		if (rec == null || rec.State != OpState.Ready)
		{
			return false;
		}
		foreach (var dep in rec.Deps)
		{
			// согласовано с Subscribe (которая проверяет .Ref != null):
			// ref без .Ref — тривиально удовлетворён и в предпроверке тоже,
			// иначе livelock Ready→fail→resubscribe каждый кадр
			if (dep?.Ref != null)
			{
				bool dependencySatisfied;
				try
				{
					dependencySatisfied = _satisfied(dep);
				}
				catch (Exception swallowed)
				{
					MpLog.Swallowed("DependencyRegistry.TryBeginApplying: _satisfied", swallowed);
					dependencySatisfied = false;
				}
				if (!dependencySatisfied)
				{
					PrecheckBlocked++;
					rec.State = OpState.WaitingDeps;
					Subscribe(rec);
					return false;
				}
			}
		}
		rec.State = OpState.Applying;
		return true;
	}

	public void Finish(OpRecord rec)
	{
		if (rec != null)
		{
			rec.State = OpState.Finished;
			Unsubscribe(rec);
			_byJson.Remove(rec.Json);
		}
	}

	public void DeferredAgain(OpRecord rec, DependencyRef[] freshDeps)
	{
		if (rec != null)
		{
			rec.State = OpState.WaitingDeps;
			Resubscribe(rec, freshDeps ?? rec.Deps);
		}
	}

	public void BackgroundSweep(IEnumerable<(string key, int ownerId)> liveOwners)
	{
		_keyOwners.Clear();
		foreach (var (key, liveOwnerId) in liveOwners)
		{
			if (!_keyOwners.TryGetValue(key, out var owners))
			{
				owners = new HashSet<int>();
				_keyOwners[key] = owners;
			}
			owners.Add(liveOwnerId);
		}
		List<string> emptyKeys = null;
		foreach (var waitingEntry in _waiting)
		{
			if (waitingEntry.Value.Count == 0)
			{
				emptyKeys ??= new List<string>();
				emptyKeys.Add(waitingEntry.Key);
			}
			else
			{
				if (!IsKeyLive(waitingEntry.Key))
				{
					continue;
				}
				var opRecords = waitingEntry.Value.ToArray();
				foreach (var record in opRecords)
				{
					if (record.State == OpState.WaitingDeps)
					{
						record.Remaining.Remove(waitingEntry.Key);
						if (record.Remaining.Count == 0)
						{
							MarkReady(record);
						}
					}
				}
			}
		}
		if (emptyKeys != null)
		{
			for (int i = 0; i < emptyKeys.Count; i++)
			{
				_waiting.Remove(emptyKeys[i]);
			}
		}
	}

	public List<string> TakeExpired(float ttlSeconds)
	{
		float now = _clock();
		List<string> expiredJsons = null;
		foreach (var operation in _byJson.Values)
		{
			// Recovery-записи из TTL исключены СОЗНАТЕЛЬНО: это повторные intents игроков,
			// их судьбу решает RecoveryRemainingKeys -> DependencyQuery, а TTL-дроп
			// молча терял бы действия игрока при долгой загрузке зависимости
			if (operation.State != OpState.Applying && !operation.Recovery && now - operation.FirstAt >= ttlSeconds)
			{
				expiredJsons ??= new List<string>();
				expiredJsons.Add(operation.Json);
			}
		}
		if (expiredJsons != null)
		{
			foreach (string json in expiredJsons)
			{
				_byJson.TryGetValue(json, out var record);
				if (record != null)
				{
					record.State = OpState.Finished;
					// Ready-запись обязана покинуть очередь сразу: DequeueReady отбрасывает
					// non-Ready лишь при извлечении, до того ReadyCount завышен и очередь
					// копит мёртвые записи (инвариант RemoveFromReady)
					RemoveFromReady(record);
					Unsubscribe(record);
				}
				_byJson.Remove(json);
			}
		}
		return expiredJsons;
	}

	/// <summary>ключи, которые реально ждут recovery-записи (прошли TTL
	/// и ждут зависимость бессрочно) — кандидатуры для DependencyQuery.
	/// Возвращает переиспользуемый буфер: список действителен до следующего
	/// вызова метода — вызывающий (DependencyRecoveryTick) потребляет его
	/// сразу, в том же кадре.</summary>
	public List<string> RecoveryRemainingKeys()
	{
		_recoveryKeysScratch.Clear();
		foreach (var record in _byJson.Values)
		{
			if (record.Recovery && record.State == OpState.WaitingDeps && record.Remaining.Count > 0)
			{
				foreach (string remainingKey in record.Remaining)
				{
					_recoveryKeysScratch.Add(remainingKey);
				}
			}
		}
		if (_recoveryKeysScratch.Count == 0)
		{
			return null;
		}
		_recoveryKeysResult.Clear();
		// AddRange по HashSet идёт быстрым путём ICollection.CopyTo — без
		// боксирования enumerator (см. такой же обход в TrackWaiting)
		_recoveryKeysResult.AddRange(_recoveryKeysScratch);
		return _recoveryKeysResult;
	}

	/// <summary>recovery-записи, ждущие конкретный ключ (для терминального
	/// исхода по AuthoritativelyRemoved/InvalidReference).</summary>
	public List<string> RecoveryJsonsWaitingKey(string key)
	{
		if (string.IsNullOrEmpty(key) || !_waiting.TryGetValue(key, out var waiting))
		{
			return null;
		}
		List<string> recoveryJsons = null;
		foreach (var record in waiting)
		{
			if (record.Recovery && record.State == OpState.WaitingDeps)
			{
				recoveryJsons ??= new List<string>();
				recoveryJsons.Add(record.Json);
			}
		}
		return recoveryJsons;
	}

	/// <summary>терминальное завершение записи (зависимость авторитетно
	/// снесена/невалидна) — запись не возвращается в ожидание.</summary>
	public bool RemoveByJson(string json)
	{
		if (string.IsNullOrEmpty(json) || !_byJson.TryGetValue(json, out var record))
		{
			return false;
		}
		record.State = OpState.Finished;
		// как в TakeExpired: Ready-запись уходит из очереди, а не ждёт отбрасывания
		// в DequeueReady
		RemoveFromReady(record);
		Unsubscribe(record);
		_byJson.Remove(json);
		return true;
	}

	/// <summary>Сброс между сессиями: recovery-записи и ключи-владельцы
	/// не переживают выгрузку мира (иначе — неограниченный рост).</summary>
	public void Reset()
	{
		_byJson.Clear();
		_waiting.Clear();
		_ready.Clear();
		_keyOwners.Clear();
		Wakeups = 0;
		Resubscribed = 0;
		ResubscribeSkipped = 0;
		PrecheckBlocked = 0;
	}

	public List<string> FlushAllToJsonList()
	{
		var operationJsons = new List<string>(_byJson.Count);
		foreach (var record in _byJson.Values)
		{
			if (record.State != OpState.Finished)
			{
				operationJsons.Add(record.Json);
			}
		}
		_byJson.Clear();
		_waiting.Clear();
		_ready.Clear();
		_keyOwners.Clear();
		return operationJsons;
	}
}
