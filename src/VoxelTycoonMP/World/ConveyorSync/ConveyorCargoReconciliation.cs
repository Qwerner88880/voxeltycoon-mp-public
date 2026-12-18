using System;
using System.Collections.Generic;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>монотонный cargoRev НА СЕГМЕНТ (хост). Каждое событие
/// (спавн/деспавн) сегмента инкрементирует его rev; снимок снимается на
/// текущем rev БЕЗ инкремента. Отбрасывание/переигрывание событий против
/// снимка — чистая арифметика rev, никакого syncing-окна.</summary>
public sealed class SegmentRevJournal
{
	private readonly Dictionary<string, long> _revs = new();

	private long _next;

	/// <summary>Очередной rev события сегмента (инкремент).</summary>
	public long Next(string segmentKey)
	{
		if (string.IsNullOrEmpty(segmentKey))
		{
			return 0;
		}
		_next++;
		_revs[segmentKey] = _next;
		return _next;
	}

	/// <summary>Текущий rev сегмента (0 — сегмент неизвестен); инкремента НЕТ.</summary>
	public long Peek(string segmentKey)
	{
		return (segmentKey != null && _revs.TryGetValue(segmentKey, out long rev)) ? rev : 0;
	}

	public void Reset()
	{
		_revs.Clear();
		_next = 0;
	}
}

/// <summary>сборка multipart-снимка сегмента. Полным считается только
/// набор частей без дыр 0..finalIndex (isFinal может прийти раньше дыры —
/// тогда снимок ждёт её закрытия).</summary>
public sealed class CargoSnapshotAssembler
{
	public sealed class Entry
	{
		public int SeqId;

		public int ItemId;

		public float Position;

		public TrackRefDto Connection;
	}

	private readonly SortedDictionary<int, List<Entry>> _parts = new();

	private int _finalIndex = -1;

	public bool Complete
	{
		get
		{
			if (_finalIndex < 0)
			{
				return false;
			}
			int expectedIndex = 0;
			foreach (int partIndex in _parts.Keys)
			{
				if (partIndex != expectedIndex)
				{
					return false;
				}
				expectedIndex++;
			}
			return expectedIndex == _finalIndex + 1;
		}
	}

	public void AddPart(int partIndex, bool isFinal, List<Entry> entries)
	{
		if (partIndex < 0)
		{
			return;
		}
		if (_parts.ContainsKey(partIndex))
		{
			// ретрансмит уже принятой части: дубликат игнорируем, НО если он приносит
			// финальность, которой у нас нет — применяем флаг, иначе Complete не
			// наступит никогда и стрим зависнет до таймаута
			if (isFinal && partIndex > _finalIndex)
			{
				_finalIndex = partIndex;
			}
			return;
		}
		_parts[partIndex] = entries ?? new List<Entry>();
		if (isFinal && partIndex > _finalIndex)
		{
			_finalIndex = partIndex;
		}
	}

	/// <summary>Записи снимка по порядку частей; валиден только на Complete.</summary>
	public List<Entry> TakeEntries()
	{
		var entries = new List<Entry>();
		foreach (var partEntries in _parts.Values)
		{
			entries.AddRange(partEntries);
		}
		return entries;
	}
}

/// <summary>событие груза в терминах сверки (нормализовано из любого
/// транспорта: одиночное сообщение или элемент батча).</summary>
public struct CargoEvent
{
	public bool Despawn;

	public int SeqId;

	public int ItemId;

	public TrackRefDto Connection;

	public float Position;

	public long Rev;
}

/// <summary>сверщик состава груза по сегментам (клиент). Управляет
/// v2-стримом: манифест → multipart-снимки → сверка каждого сегмента с
/// воспроизведением событий rev &gt; снимка. Бюджет: ≤N свёрок за Tick
/// (стиль «бюджет по-попыточно»). Сегменты клиента, отсутствующие в
/// манифесте, — ПУСТОЙ снимок по определению (лишний груз удаляется).
/// 3 подряд несошедшихся стрима → LegacyResyncRecommended (аварийный путь).</summary>
public sealed class CargoSegmentReconciler
{
	private const int ReconcileBudgetPerTick = 2;
	public const float StreamTimeoutSeconds = 15f;

	private sealed class SegmentState
	{
		public CargoSnapshotAssembler Assembler = new();

		public Queue<CargoEvent> Buffer = new();

		public long SnapshotRev;
	}

	private readonly Func<float> _clock;
	private readonly Func<string, List<int>> _localCargoIdsOnSegment;
	private readonly Action<int> _despawnLocal;
	private readonly Action<CargoSnapshotAssembler.Entry> _spawnFromSnapshot;
	private readonly Action<CargoEvent> _applyEvent;
	private readonly Action<string> _log;

	private readonly Action<string, int, float> _onSegmentReconciled;

	private string _streamWorldId;
	private float _streamStartedAt = -999f;
	private int _streamSnapshotId;
	private bool _snapshotIdLatched;
	private readonly Dictionary<string, SegmentState> _segments = new();
	private readonly Queue<string> _reconcileReady = new();

	// id записей ВСЕХ снимков стрима: снимок сегмента — состав на момент снимка,
	// а локальный сегмент груза считается по ТЕКУЩЕЙ связи, и груз, ушедший
	// клиентской симуляцией из A в B за окно стрима, у хоста есть (снимок A) —
	// он не «лишний» в B. Копим по мере прихода частей, а сверка идёт только по
	// полному набору стрима (Tick) — иначе ранний сегмент деспавнил бы груз
	// снимка, который ещё в пути
	private readonly HashSet<int> _streamSnapshotIds = new();

	public int ConsecutiveStreamFailures;

	public long SegmentsReconciled;

	public long EventsDroppedStale;

	public long EventsReplayed;

	public long ExtraRemoved;

	public long MissingSpawned;

	public bool StreamActive => _segments.Count > 0;

	public bool LegacyResyncRecommended => ConsecutiveStreamFailures >= 3;

	/// <summary>Постстримовая верификация: сумма записей всех снимков стрима —
	/// сколько груза должно быть у клиента после его применения. -1 — стрим
	/// не завершался/был отброшен таймаутом.</summary>
	public int LastStreamExpectedTotal { get; private set; } = -1;

	/// <summary>Когда (по часам клиента) верифицирован последний закрытый стрим; -1 — не верифицирован.</summary>
	public float LastStreamVerifiedAt { get; set; } = -1f;

	/// <summary>Хоть один сегмент стрима потребовал исправлений (лишние/недостающие).</summary>
	public bool LastStreamHadDivergence { get; private set; }

	public CargoSegmentReconciler(Func<float> clock, Func<string, List<int>> localCargoIdsOnSegment, Action<int> despawnLocal,
		Action<CargoSnapshotAssembler.Entry> spawnFromSnapshot, Action<CargoEvent> applyEvent, Action<string> log = null,
		Action<string, int, float> onSegmentReconciled = null)
	{
		_clock = clock ?? (() => 0f);
		_localCargoIdsOnSegment = localCargoIdsOnSegment ?? (_ => null);
		_despawnLocal = despawnLocal ?? (_ => { });
		_spawnFromSnapshot = spawnFromSnapshot ?? (_ => { });
		_applyEvent = applyEvent ?? (_ => { });
		_log = log ?? (_ => { });
		_onSegmentReconciled = onSegmentReconciled ?? ((string _, int _, float _) => { });
	}

	/// <summary>Манифест хоста: сегменты с грузом + их rev на момент манифеста.
	/// Сегменты клиента вне манифеста — пустой снимок (сверка немедленно).
	/// Манифест чужого мира игнорируется целиком.</summary>
	public void OnManifest(string worldId, string[] segmentKeys, long[] segmentRevs, List<string> localSegmentKeys)
	{
		if (_segments.Count > 0)
		{
			_log("CARGO-RECON: stream already active — manifest ignored");
			return;
		}
		if (string.IsNullOrEmpty(worldId) || !string.Equals(worldId, MultiplayerState.WorldInstanceId, StringComparison.Ordinal))
		{
			_log("CARGO-RECON: manifest of stale world — ignored");
			return;
		}
		_streamWorldId = worldId;
		_streamStartedAt = _clock();
		_streamSnapshotIds.Clear();
		LastStreamExpectedTotal = 0;
		LastStreamHadDivergence = false;
		LastStreamVerifiedAt = -1f;
		var manifestKeys = new HashSet<string>();
		for (int i = 0; i < (segmentKeys?.Length ?? 0); i++)
		{
			string segmentKey = segmentKeys[i];
			if (string.IsNullOrEmpty(segmentKey) || !manifestKeys.Add(segmentKey))
			{
				continue;
			}
			var segment = new SegmentState
			{
				SnapshotRev = (segmentRevs != null && i < segmentRevs.Length) ? segmentRevs[i] : 0L
			};
			_segments[segmentKey] = segment;
		}
		if (localSegmentKeys != null)
		{
			foreach (string localSegmentKey in localSegmentKeys)
			{
				if (!string.IsNullOrEmpty(localSegmentKey) && !manifestKeys.Contains(localSegmentKey))
				{
					var emptyState = new SegmentState();
					emptyState.Assembler.AddPart(0, isFinal: true, new List<CargoSnapshotAssembler.Entry>());
					_segments[localSegmentKey] = emptyState;
					_reconcileReady.Enqueue(localSegmentKey);
				}
			}
		}
		_log($"CARGO-RECON: stream opened, {_segments.Count} segment(s)");
	}

	/// <summary>Часть снимка сегмента. Чужой мир — мимо. Часть неизвестного
	/// сегмента отбрасывается (манифест не пришёл — census перезапросит стрим).
	/// Часть другого поколения стрима (чужой snapshotId) — тоже: манифест нового
	/// стрима игнорируется пока активен старый, и вливание его частей в старый
	/// ассемблер даёт снимок, склеенный из двух миров.</summary>
	public void OnSnapshotPart(string worldId, string segmentKey, int snapshotId, int partIndex, bool isFinal, long rev,
		List<CargoSnapshotAssembler.Entry> entries)
	{
		if (_segments.Count == 0
			|| !string.Equals(worldId, _streamWorldId, StringComparison.Ordinal)
			|| string.IsNullOrEmpty(segmentKey)
			|| !_segments.TryGetValue(segmentKey, out var segment))
		{
			return;
		}
		// стрим одного поколения: первый пришедший snapshotId фиксируется, части
		// других поколений (повторный запрос до закрытия старого стрима) не смешиваются
		if (!_snapshotIdLatched)
		{
			_streamSnapshotId = snapshotId;
			_snapshotIdLatched = true;
		}
		else if (snapshotId != _streamSnapshotId)
		{
			_log($"CARGO-RECON: snapshot part of another stream ({snapshotId} != {_streamSnapshotId}) — dropped");
			return;
		}
		segment.Assembler.AddPart(partIndex, isFinal, entries);
		// копим id по мере прихода частей (дубли-ретрансмиты безвредны): сверка
		// стартует только по полному набору снимков стрима (Tick), так что к её
		// началу множество уже полно; мусорный отрицательный индекс AddPart
		// отбрасывает — тут делаем то же
		if (partIndex >= 0 && entries != null)
		{
			for (int i = 0; i < entries.Count; i++)
			{
				_streamSnapshotIds.Add(entries[i].SeqId);
			}
		}
		if (rev > segment.SnapshotRev)
		{
			segment.SnapshotRev = rev;
		}
		if (segment.Assembler.Complete && !_reconcileReady.Contains(segmentKey))
		{
			_reconcileReady.Enqueue(segmentKey);
		}
	}

	/// <summary>Событие груза: если сегмент в активном стриме — буферизуется
	/// (возврат true, обычный путь не зовётся); иначе — обычная обработка
	/// (возврат false). Сегмент без ключа никогда не буферизуется.</summary>
	public bool OnEvent(string segmentKey, CargoEvent ev)
	{
		if (_segments.Count == 0 || string.IsNullOrEmpty(segmentKey) || !_segments.TryGetValue(segmentKey, out var segment))
		{
			return false;
		}
		segment.Buffer.Enqueue(ev);
		return true;
	}

	/// <summary>Таймауты стрима + сверка готовых сегментов с бюджетом.</summary>
	public void Tick()
	{
		float now = _clock();
		if (_segments.Count > 0 && now - _streamStartedAt > StreamTimeoutSeconds)
		{
			_log($"CARGO-RECON: stream timeout — discarding {_segments.Count} segment(s)");
			CloseStream(failed: true);
			return;
		}
		// сверка консультирует _streamSnapshotIds — множество полно, только когда
		// пришли снимки ВСЕХ сегментов стрима: ранняя сверка успела бы деспавнуть
		// живой груз, который ещё в не пришедшем снимке соседа (churn: despawn
		// здесь → respawn позицией снимка там). Бюджет размазывает работу по
		// кадрам, а не торопит первую сверку
		if (_reconcileReady.Count > 0 && !AllSnapshotsArrived())
		{
			return;
		}
		int reconcileCount = Math.Min(ReconcileBudgetPerTick, _reconcileReady.Count);
		for (int i = 0; i < reconcileCount; i++)
		{
			string segmentKey = _reconcileReady.Dequeue();
			if (_segments.TryGetValue(segmentKey, out var segment) && segment.Assembler.Complete)
			{
				Reconcile(segmentKey, segment);
			}
		}
	}

	/// <summary>Снимки всех сегментов стрима пришли целиком (каждый multipart собран).</summary>
	private bool AllSnapshotsArrived()
	{
		foreach (var segment in _segments.Values)
		{
			if (!segment.Assembler.Complete)
			{
				return false;
			}
		}
		return true;
	}

	private void Reconcile(string segmentKey, SegmentState state)
	{
		var entries = state.Assembler.TakeEntries();
		var localIds = _localCargoIdsOnSegment(segmentKey) ?? new List<int>();
		int removedCount = 0;
		foreach (int localId in localIds)
		{
			// «лишний» — вне снимков ВСЕГО стрима, а не одного сегмента: снимок
			// описывает связь груза на момент снимка, а локальный состав — по
			// текущей связи; груз, ушедший из A в B клиентской симуляцией, есть
			// у хоста (снимок A), и деспавн в B с последующим respawn позицией
			// снимка в A откатывал бы его позицию до состояния на снимке
			if (!_streamSnapshotIds.Contains(localId))
			{
				// каждый callback изолирован: одно битое грузовое место не должно
				// обрывать сверку сегмента и заклинивать весь стрим
				try
				{
					_despawnLocal(localId);
					removedCount++;
				}
				catch (Exception callbackError)
				{
					MpLog.Dbg($"CargoSegmentReconciler.Reconcile failed near _despawnLocal: {callbackError.Message}");
				}
			}
		}
		int spawnedCount = 0;
		var localIdSet = new HashSet<int>(localIds);
		foreach (var missingEntry in entries)
		{
			if (!localIdSet.Contains(missingEntry.SeqId))
			{
				try
				{
					_spawnFromSnapshot(missingEntry);
					spawnedCount++;
				}
				catch (Exception spawnError)
				{
					MpLog.Dbg($"CargoSegmentReconciler.Reconcile failed near _spawnFromSnapshot: {spawnError.Message}");
				}
			}
		}
		long staleDropped = 0;
		long replayedCount = 0;
		while (state.Buffer.Count > 0)
		{
			var buffered = state.Buffer.Dequeue();
			// SnapshotRev >= 0 всегда (default 0): снапшот уже содержит эффекты всех
			// событий с rev <= SnapshotRev, включая legacy rev=0 — раньше rev=0
			// никогда не фильтровался и применялся повторно поверх снапшота
			if (buffered.Rev <= state.SnapshotRev)
			{
				staleDropped++;
				continue;
			}
			try
			{
				_applyEvent(buffered);
				replayedCount++;
			}
			catch (Exception applyError)
			{
				MpLog.Dbg($"CargoSegmentReconciler.Reconcile failed near _applyEvent: {applyError.Message}");
			}
		}
		ExtraRemoved += removedCount;
		MissingSpawned += spawnedCount;
		LastStreamExpectedTotal += entries.Count;
		if (removedCount > 0 || spawnedCount > 0)
		{
			LastStreamHadDivergence = true;
		}
		EventsDroppedStale += staleDropped;
		EventsReplayed += replayedCount;
		SegmentsReconciled++;
		try
		{
			_onSegmentReconciled(segmentKey, entries.Count, _streamStartedAt);
		}
		catch (Exception callbackError)
		{
			MpLog.Dbg($"CargoSegmentReconciler.Reconcile: _onSegmentReconciled failed: {callbackError.Message}");
		}
		_segments.Remove(segmentKey);
		_log(
			$"CARGO-RECON: segment {segmentKey} ok: -{removedCount} extra, +{spawnedCount} missing, replay {replayedCount}, drop "
				+ $"{staleDropped} (rev<={state.SnapshotRev})");
		if (_segments.Count == 0)
		{
			CloseStream(failed: false);
		}
	}

	private void CloseStream(bool failed)
	{
		_segments.Clear();
		_reconcileReady.Clear();
		_streamWorldId = null;
		_snapshotIdLatched = false;
		_streamSnapshotId = 0;
		if (failed)
		{
			LastStreamExpectedTotal = -1;
			ConsecutiveStreamFailures++;
		}
		else
		{
			// успех сбрасывает счётчик ПОЛНОСТЬЮ: серия "сбой-успех-сбой-успех" не должна
			// копить счётчик к порогу полного ресинка (раньше успех декрементировал на 1)
			ConsecutiveStreamFailures = 0;
		}
	}

	public void Reset()
	{
		_segments.Clear();
		_reconcileReady.Clear();
		_streamWorldId = null;
		_snapshotIdLatched = false;
		_streamSnapshotId = 0;
		ConsecutiveStreamFailures = 0;
	}
}
