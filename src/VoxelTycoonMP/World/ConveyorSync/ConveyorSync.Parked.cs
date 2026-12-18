using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;
// Грузы на конвейерах, клиент: появления, для которых ещё нет сегмента пути, ждут его здесь.
public partial class ConveyorSync
{
	private float _nextParkedRetry;

	internal static Func<float> ParkedClock = () => Time.realtimeSinceStartup;

	internal static (int applied, int blocked) RotateParkedOrder(List<int> order,
		Func<int, bool> tryApply, int take, Func<bool> shouldStop = null)
	{
		int appliedCount = 0;
		int blockedCount = 0;
		int attemptCount = Math.Min(take, order.Count);
		for (int i = 0; i < attemptCount; i++)
		{
			int id = order[0];
			order.RemoveAt(0);
			bool applied;
			try
			{
				applied = tryApply(id);
			}
			catch (Exception exApply)
			{
				// id уже снят с очереди: исключение из tryApply теряло его до 60-с
				// экспирации и обрывало остаток кадра — изолируем элемент (как соседние
				// пути), id возвращается в очередь
				MpLog.Dbg($"RotateParkedOrder: tryApply {id} failed: {exApply.Message}");
				applied = false;
			}
			if (applied)
			{
				appliedCount++;
			}
			else
			{
				order.Add(id);
				blockedCount++;
			}
			if (shouldStop != null && i + 1 < attemptCount && shouldStop())
			{
				break;
			}
		}
		return (applied: appliedCount, blocked: blockedCount);
	}

	public void WakeParkedSpawns()
	{
		if (_parkedSpawns.Count > 0)
		{
			_nextParkedRetry = 0f;
		}
	}

	public int WakeParkedByKey(string trackKey)
	{
		if (string.IsNullOrEmpty(trackKey) || _parkedSpawns.Count == 0)
		{
			return 0;
		}
		List<int> woken = null;
		foreach (var parked in _parkedKeyOf)
		{
			if (string.Equals(parked.Value, trackKey, StringComparison.Ordinal))
			{
				woken ??= new List<int>();
				woken.Add(parked.Key);
			}
		}
		if (woken == null)
		{
			return 0;
		}
		for (int index = woken.Count - 1; index >= 0; index--)
		{
			_parkedOrder.Remove(woken[index]);
			_parkedOrder.Insert(0, woken[index]);
		}
		_nextParkedRetry = 0f;
		_byKeyWakeups += woken.Count;
		return woken.Count;
	}

	public void UpdateParkedSpawns()
	{
		ProcessBatchBacklog();
		_reconciler?.Tick();
		VerifyStreamTotals();
		if (_parkedSpawns.Count == 0 || Time.unscaledTime < _nextParkedRetry)
		{
			return;
		}
		_nextParkedRetry = Time.unscaledTime + 2f;
		float budgetStart = ParkedClock();
		(int, int) rotationResult = RotateParkedOrder(_parkedOrder, id =>
		{
			if (!_parkedSpawns.TryGetValue(id, out var parked))
			{
				return true;
			}
			if (TryApplySpawn(parked))
			{
				_parkedSpawns.Remove(id);
				_parkedAt.Remove(id);
				_parkedKeyOf.Remove(id);
				return true;
			}
			return false;
		}, 128, () => ParkedClock() - budgetStart >= 0.004f);
		bool budgetExhausted = rotationResult.Item1 + rotationResult.Item2 >= 128 || ParkedClock() - budgetStart >= 0.004f;
		// базовый темп +2 с уже выставлен выше; переопределяем только на быстрый
		// дренаж 0.2 с — бюджет исчерпан, а очередь ещё не пуста
		if (_parkedOrder.Count > 0 && budgetExhausted)
		{
			_nextParkedRetry = Time.unscaledTime + 0.2f;
		}
		List<int> expired = null;
		float now = Time.unscaledTime;
		float sweepStart = ParkedClock();
		int checkedCount = 0;
		foreach (var parkedSpawn in _parkedSpawns)
		{
			if ((++checkedCount & 0xF) == 0 && ParkedClock() - sweepStart >= 0.004f)
			{
				MpLog.Dbg($"Parked expiry sweep budget-exhausted after {checkedCount} — continue next frame");
				break;
			}
			if (_parkedAt.TryGetValue(parkedSpawn.Key, out var parkedAt) && now - parkedAt > 60f)
			{
				expired ??= new List<int>();
				expired.Add(parkedSpawn.Key);
			}
		}
		if (expired != null)
		{
			// разовая чистка может снять сотни застрявших спавнов: Remove(id) из
			// списка в цикле — O(n²), Error на каждый id — лог-спам; соседние пути
			// (census, свёрщик Д4) логируют агрегатно
			var expiredIds = new HashSet<int>(expired);
			for (int index = 0; index < expired.Count; index++)
			{
				_parkedSpawns.Remove(expired[index]);
				_parkedAt.Remove(expired[index]);
				_parkedKeyOf.Remove(expired[index]);
			}
			_parkedOrder.RemoveAll(expiredIds.Contains);
			MpLog.Error($"{expired.Count} CARGO spawn(s) parked for 60s — dropping (census will reconcile)");
		}
	}
}
