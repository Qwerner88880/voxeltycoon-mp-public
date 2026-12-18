using System;
using System.Collections.Generic;

namespace VoxelTycoonMP;

/// <summary>журнал недавних удалений у ХОСТА — единственный источник
/// статуса AuthoritativelyRemoved. Записи живут TTL (60с): давний снос уже не
/// доказывает ничего (объект могли перестроить на том же месте), поэтому
/// только свежая запись даёт терминальный исход. Журнал привязан к миру:
/// при смене WorldInstanceId полностью сбрасывается.</summary>
public sealed class DependencyRemovalJournal
{
	private readonly float _ttlSeconds;
	private readonly Dictionary<string, long> _worldSeqs = new();
	private readonly Dictionary<string, float> _recordedAt = new();
	private string _worldId;

	public DependencyRemovalJournal(float ttlSeconds = 60f)
	{
		_ttlSeconds = ttlSeconds;
	}

	public int Count => _worldSeqs.Count;

	/// <summary>Сброс при смене мира: записи старого мира — не доказательство
	/// для нового (те же координаты — другой мир).</summary>
	public void BindWorld(string worldId, float now)
	{
		if (!string.Equals(_worldId, worldId, StringComparison.Ordinal))
		{
			_worldId = worldId;
			_worldSeqs.Clear();
			_recordedAt.Clear();
		}
	}

	public void Record(IEnumerable<string> keys, long worldSeq, float now)
	{
		if (keys == null)
		{
			return;
		}
		Prune(now);
		foreach (string key in keys)
		{
			if (string.IsNullOrEmpty(key))
			{
				continue;
			}
			_worldSeqs[key] = worldSeq;
			_recordedAt[key] = now;
		}
	}

	public bool TryGetRecent(string key, float now, out long worldSeq)
	{
		worldSeq = 0;
		Prune(now);
		if (!_worldSeqs.TryGetValue(key, out worldSeq))
		{
			return false;
		}
		return now - _recordedAt[key] <= _ttlSeconds;
	}

	private void Prune(float now)
	{
		if (_recordedAt.Count == 0)
		{
			return;
		}
		List<string> expiredKeys = null;
		foreach (var recorded in _recordedAt)
		{
			if (now - recorded.Value > _ttlSeconds)
			{
				expiredKeys ??= new List<string>();
				expiredKeys.Add(recorded.Key);
			}
		}
		if (expiredKeys == null)
		{
			return;
		}
		foreach (string expiredKey in expiredKeys)
		{
			_worldSeqs.Remove(expiredKey);
			_recordedAt.Remove(expiredKey);
		}
	}
}

/// <summary>клиентский планировщик запросов состояния зависимостей
/// (recovery-записи, ждущие вечно). Семантика по плану:
/// NoAnswer — таймаут, состояние восстановления, НЕ доказательство (бэкофф);
/// NotFoundAtCheck — на момент проверки не было — ждём дальше, повтор реже;
/// AuthoritativelyRemoved / InvalidReference — терминальный исход;
/// ExistsAtCheck — только факт ответа хоста: готовностью НЕ является
/// (поправка №1), по факту запрашивается ресинк именно этой зависимости.</summary>
public sealed class DependencyQueryScheduler
{
	public const byte StatusExistsAtCheck = 0;
	public const byte StatusNotFoundAtCheck = 1;
	public const byte StatusAuthoritativelyRemoved = 2;
	public const byte StatusInvalidReference = 3;

	public const float MinIntervalSeconds = 5f;
	public const float InFlightTimeoutSeconds = 10f;
	public const float NotFoundRetrySeconds = 60f;
	private const float ExistsRetrySeconds = 30f;
	private const float NoAnswerBackoffBaseSeconds = 20f;
	private const float NoAnswerBackoffCapSeconds = 120f;
	private const int MaxKeysPerQuery = 32;

	private sealed class KeyState
	{
		public float NextQueryAt;

		public int Attempts;

		public bool Terminal;
	}

	private readonly Func<float> _clock;
	private readonly Func<int> _nextRequestId;
	private readonly Action<string> _requestResync;
	private readonly Action<string, byte, long> _onTerminal;
	private readonly Action<string> _log;

	private readonly Dictionary<string, KeyState> _keys = new();

	// переиспользуемые буферы горячего пути: TrackWaiting зовётся каждый
	// клиентский кадр и не должна аллоцировать в установившемся режиме
	private readonly HashSet<string> _waitingScratch = new();

	// зеркалит _inFlightKeys: O(1)-проверка «ключ в полёте» вместо
	// линейного Array.IndexOf по каждому отслеживаемому ключу
	private readonly HashSet<string> _inFlightKeySet = new();

	private int _inFlightRequestId;
	private string[] _inFlightKeys;
	private string _inFlightWorldId;
	private float _inFlightSentAt = -999f;
	private float _lastQueryAt = -999f;

	public long QueriesSent;

	public long NoAnswers;

	public long TerminalResolved;

	public long ResyncsRequested;

	public int TrackedCount => _keys.Count;

	public DependencyQueryScheduler(Func<float> clock, Func<int> nextRequestId, Action<string> requestResync,
		Action<string, byte, long> onTerminal, Action<string> log = null)
	{
		_clock = clock ?? (() => 0f);
		_nextRequestId = nextRequestId ?? (() => 0);
		_requestResync = requestResync ?? (_ => { });
		_onTerminal = onTerminal ?? ((_, _, _) => { });
		_log = log ?? (_ => { });
	}

	/// <summary>Сброс между сессиями — зеркало DependencyRegistry.Reset из того же
	/// ResetStaticSessionState: ключи, in-flight и бэкофф прошлой сессии не переживают
	/// переподключение. Иначе брошенный запрос до InFlightTimeoutSeconds блокировал
	/// новые, а после таймаута штрафовал унаследованные ключи бэкоффом как NoAnswer.</summary>
	public void Reset()
	{
		_keys.Clear();
		ClearInFlight();
		_lastQueryAt = -999f;
		QueriesSent = 0;
		NoAnswers = 0;
		TerminalResolved = 0;
		ResyncsRequested = 0;
	}

	/// <summary>Синхронизация отслеживаемых ключей с текущим множеством
	/// recovery-записей: исчезнувшие перестают опрашиваться, новые — сразу due.
	/// Ключи активного запроса не трогаем (ответ придёт по эху RequestId).</summary>
	public void TrackWaiting(IEnumerable<string> waitingKeys)
	{
		// покой — обычное состояние: реестр без recovery-ожиданий отдаёт null,
		// отслеживаемых ключей нет — выходим без аллокаций и без снятия часов
		if (waitingKeys == null && _keys.Count == 0)
		{
			return;
		}
		float now = _clock();
		_waitingScratch.Clear();
		// List<string> от RecoveryRemainingKeys перечисляем по конкретному типу:
		// интерфейсный foreach (внутри UnionWith) боксирует enumerator —
		// лишние ~40 байт мусора каждый кадр горячего пути
		if (waitingKeys is List<string> waitingList)
		{
			foreach (string key in waitingList)
			{
				_waitingScratch.Add(key);
			}
		}
		else if (waitingKeys != null)
		{
			_waitingScratch.UnionWith(waitingKeys);
		}
		List<string> staleKeys = null;
		foreach (var pair in _keys)
		{
			if (!_waitingScratch.Contains(pair.Key) && (pair.Value.Terminal || _inFlightKeys == null || !_inFlightKeySet.Contains(pair.Key)))
			{
				staleKeys ??= new List<string>();
				staleKeys.Add(pair.Key);
			}
		}
		if (staleKeys != null)
		{
			foreach (string staleKey in staleKeys)
			{
				_keys.Remove(staleKey);
			}
		}
		foreach (string dependencyKey in _waitingScratch)
		{
			if (string.IsNullOrEmpty(dependencyKey))
			{
				continue;
			}
			if (!_keys.TryGetValue(dependencyKey, out var keyState))
			{
				_keys[dependencyKey] = new KeyState
				{
					NextQueryAt = now
				};
			}
			else if (keyState.Terminal)
			{
				keyState.Terminal = false;
				keyState.NextQueryAt = now;
				keyState.Attempts = 0;
			}
		}
	}

	/// <summary>NoAnswer: таймаут активного запроса — только бэкофф, никаких
	/// выводов о судьбе зависимостей.</summary>
	public void Tick()
	{
		float now = _clock();
		if (_inFlightKeys == null || now - _inFlightSentAt <= InFlightTimeoutSeconds)
		{
			return;
		}
		NoAnswers++;
		_log("DEP-QUERY timeout (no answer) — backoff, not a verdict");
		string[] inFlightKeys = _inFlightKeys;
		foreach (string dependencyKey in inFlightKeys)
		{
			if (_keys.TryGetValue(dependencyKey, out var keyState) && !keyState.Terminal)
			{
				keyState.Attempts++;
				float backoffSeconds = NoAnswerBackoffBaseSeconds * (float)Math.Pow(2.0, Math.Min(keyState.Attempts - 1, 5));
				keyState.NextQueryAt = now + Math.Min(backoffSeconds, NoAnswerBackoffCapSeconds);
			}
		}
		ClearInFlight();
	}

	public bool TryBeginQuery(string worldId, out int requestId, out string[] keys)
	{
		requestId = 0;
		keys = null;
		float now = _clock();
		if (_inFlightKeys != null || now - _lastQueryAt < MinIntervalSeconds)
		{
			return false;
		}
		List<string> eligibleKeys = null;
		foreach (var pair in _keys)
		{
			if (!pair.Value.Terminal && pair.Value.NextQueryAt <= now)
			{
				eligibleKeys ??= new List<string>();
				eligibleKeys.Add(pair.Key);
				if (eligibleKeys.Count >= MaxKeysPerQuery)
				{
					break;
				}
			}
		}
		if (eligibleKeys == null || eligibleKeys.Count == 0)
		{
			return false;
		}
		requestId = _nextRequestId();
		keys = eligibleKeys.ToArray();
		_inFlightRequestId = requestId;
		_inFlightKeys = keys;
		_inFlightKeySet.Clear();
		_inFlightKeySet.UnionWith(keys);
		_inFlightWorldId = worldId;
		_inFlightSentAt = now;
		_lastQueryAt = now;
		QueriesSent++;
		return true;
	}

	/// <summary>Обработка ответа хоста. Строгая привязка: RequestId,
	/// WorldInstanceId и эхо ключей (позиционно) должны совпадать с активным
	/// запросом, иначе ответ игнорируется (не «invalid», просто чужой/поздний).</summary>
	public bool HandleStatus(int requestId, string worldId, string[] keys, byte[] statuses, long[] worldSeqs)
	{
		if (_inFlightKeys == null
			|| requestId != _inFlightRequestId
			|| keys == null
			|| statuses == null
			|| keys.Length != statuses.Length
			|| keys.Length != _inFlightKeys.Length
			|| !string.Equals(worldId, _inFlightWorldId, StringComparison.Ordinal))
		{
			return false;
		}
		// статусы привязаны к позициям запрошенных ключей (честный хост эхом
		// возвращает массив запроса): переставленный/подменённый массив — чужой
		// ответ, терминальный вердикт не должен падать на незапрошенный ключ
		for (int i = 0; i < keys.Length; i++)
		{
			if (!string.Equals(keys[i], _inFlightKeys[i], StringComparison.Ordinal))
			{
				return false;
			}
		}
		float now = _clock();
		for (int i = 0; i < keys.Length; i++)
		{
			string dependencyKey = keys[i];
			if (string.IsNullOrEmpty(dependencyKey) || !_keys.TryGetValue(dependencyKey, out var keyState))
			{
				continue;
			}
			byte status = statuses[i];
			long worldSequence = (worldSeqs != null && i < worldSeqs.Length) ? worldSeqs[i] : 0;
			switch (status)
			{
				case StatusExistsAtCheck:
					keyState.NextQueryAt = now + ExistsRetrySeconds;
					keyState.Attempts = 0;
					ResyncsRequested++;
					try
					{
						_requestResync(dependencyKey);
					}
					catch (Exception ex)
					{
						_log($"DEP-QUERY resync request failed: {ex.Message}");
					}
					break;
				case StatusNotFoundAtCheck:
					keyState.NextQueryAt = now + NotFoundRetrySeconds;
					keyState.Attempts = 0;
					break;
				case StatusAuthoritativelyRemoved:
				case StatusInvalidReference:
					keyState.Terminal = true;
					keyState.NextQueryAt = float.MaxValue;
					TerminalResolved++;
					try
					{
						_onTerminal(dependencyKey, status, worldSequence);
					}
					catch (Exception terminalHandlerError)
					{
						_log($"DEP-QUERY terminal handler failed: {terminalHandlerError.Message}");
					}
					break;
				default:
					_log($"DEP-QUERY unknown status {status} for key {dependencyKey}");
					break;
			}
		}
		ClearInFlight();
		return true;
	}

	private void ClearInFlight()
	{
		_inFlightKeys = null;
		_inFlightKeySet.Clear();
		_inFlightWorldId = null;
		_inFlightRequestId = 0;
	}
}
