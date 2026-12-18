using System;
using System.Collections.Generic;
using System.Threading;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Отбрасывает опоздавшие пакеты периодических потоков (по номеру пакета и миру).
public static class StaleGuard
{
	private static long _outgoing;

	// История принятых seq — ПО КАЖДОМУ миру отдельно (LRU 4 миров): поздний
	// пакет ПРОШЛОГО мира сравнивается с историей СВОЕГО мира (там уже принят
	// больший seq — он честно stale), а первый пакет НОВОГО мира (легитимная
	// смена мира) стартует с чистого листа. Раньше смена worldId сбрасывала
	// историю целиком: old-world/seq1 приезжал после current/seq100 и
	// признавался свежим.
	private const int MaxTrackedWorlds = 4;

	private static readonly Dictionary<string, Dictionary<MsgType, long>> _lastAcceptedByWorld =
		new(StringComparer.Ordinal);

	private static readonly List<string> _worldRecency = new();

	// Вытесненный из LRU мир раньше терял историю ЦЕЛИКОМ — и опоздавший пакет
	// уже вытесненного мира проходил IsStale как свежий (истории нет → false)
	// и мог регрессировать состояние прошлого мира. Теперь вытеснение оставляет
	// надгробие: максимум seq, принятого в этом мире по всем типам, — опоздавший
	// пакет заведомо не выше его и остаётся stale. На НОВЫЙ мир надгробие не
	// срабатывает: WorldInstanceId — свежий GUID на каждый старт мира
	// (ModEntry.ResetStateForNewWorld), повториться не может. Живой истории
	// вытесненного мира уже нет, per-type точность не нужна; надгробия
	// ограничены своим FIFO и копеечны (строка + long на мир).
	private const int MaxEvictedWorlds = 16;

	private static readonly Dictionary<string, long> _evictedWorldMaxSeq = new(StringComparer.Ordinal);

	private static readonly Queue<string> _evictedOrder = new();

	public static long NextOutgoing()
	{
		return Interlocked.Increment(ref _outgoing);
	}

	public static bool IsStale(MsgType type, string worldId, long seq)
	{
		if (seq == 0 || string.IsNullOrEmpty(worldId))
		{
			return false;
		}
		if (_lastAcceptedByWorld.TryGetValue(worldId, out var lastAccepted) && lastAccepted.TryGetValue(type, out var lastSeq))
		{
			return seq <= lastSeq;
		}
		// живой истории нет — мир мог быть вытеснен из LRU: сверяемся с надгробием
		return _evictedWorldMaxSeq.TryGetValue(worldId, out var evictedMax) && seq <= evictedMax;
	}

	public static void Accept(MsgType type, string worldId, long seq)
	{
		if (seq == 0 || string.IsNullOrEmpty(worldId))
		{
			return;
		}
		if (!_lastAcceptedByWorld.TryGetValue(worldId, out var lastAccepted))
		{
			if (_worldRecency.Count >= MaxTrackedWorlds)
			{
				string oldest = _worldRecency[0];
				_worldRecency.RemoveAt(0);
				_lastAcceptedByWorld.TryGetValue(oldest, out var evictedHistory);
				_lastAcceptedByWorld.Remove(oldest);
				RememberEvicted(oldest, evictedHistory);
			}
			lastAccepted = new Dictionary<MsgType, long>();
			_lastAcceptedByWorld[worldId] = lastAccepted;
		}
		else
		{
			_worldRecency.Remove(worldId);
		}
		_worldRecency.Add(worldId);
		lastAccepted[type] = seq;
	}

	// Надгробие вытесненного мира: максимум seq, когда-либо принятого в нём.
	// Повторное вытеснение того же мира (клиент вернулся и снова ушёл) лишь
	// поднимает максимум — порядок FIFO при этом не дублируется.
	private static void RememberEvicted(string worldId, Dictionary<MsgType, long> history)
	{
		if (history == null)
		{
			return;
		}
		long max = 0;
		foreach (long seq in history.Values)
		{
			if (seq > max)
			{
				max = seq;
			}
		}
		if (_evictedOrder.Count >= MaxEvictedWorlds)
		{
			_evictedWorldMaxSeq.Remove(_evictedOrder.Dequeue());
		}
		if (!_evictedWorldMaxSeq.ContainsKey(worldId))
		{
			_evictedOrder.Enqueue(worldId);
		}
		_evictedWorldMaxSeq[worldId] = max;
	}

	public static void Reset()
	{
		_outgoing = 0;
		_lastAcceptedByWorld.Clear();
		_worldRecency.Clear();
		_evictedWorldMaxSeq.Clear();
		_evictedOrder.Clear();
	}
}
