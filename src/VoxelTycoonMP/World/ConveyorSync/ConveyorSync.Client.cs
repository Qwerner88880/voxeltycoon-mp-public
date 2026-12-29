using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;
// Грузы на конвейерах, клиент: приём появлений и исчезновений, перепись, полная пересинхронизация.
public partial class ConveyorSync
{
	private float _nextCensusRequestAt;

	private float _nextCensusBroadcastAt;

	private readonly List<NetMessage> _batchBacklog = new();

	// Обратный индекс к _batchBacklog (симметрия _clientSeqIdOf): деспавны идут
	// пачками до DespawnBatchSize, а бэклог в пике джойна копится быстрее
	// дренажа — без индекса каждый деспавн линейно сканирует список, хотя
	// обычному деспавну (груз уже в мире) в бэклоге искать нечего. Все точки
	// правки _batchBacklog синхронно обновляют пару.
	private readonly HashSet<int> _backlogSeqIds = new();

	// Обратный индекс к _clientCargoes («cargo → seqId», симметрия хостового
	// _hostIds): OnLocalDespawn срабатывает на КАЖДОМ локальном деспавне (штатное
	// потребление груза симуляцией клиента), и без индекса забывание номера —
	// линейный проход по всему словарю. Игра переиспользует объекты грузов из
	// пула (ConveyorCargoManager.Despawn → пул, Spawn ← пул), поэтому индекс ведёт
	// последний номер объекта: все точки правки _clientCargoes синхронно
	// обновляют пару словарей (при смене номера объекта старая пара снимается).
	private readonly Dictionary<ConveyorCargo, int> _clientSeqIdOf = new();

	// События груза, пришедшие между запросом v2-ресинка и манифестом: манифест
	// хост паркует за replay-бэклогом пира (SendToPeerKey), а бинарные батчи
	// тому же пиру уходят напрямую — событие обгоняет стрим, применяется до его
	// открытия, и сверка потом снимает его груз как «лишний» (спавн уже потреблён,
	// назад никто не спавнит — до следующего census). Держим такие события при
	// себе и по манифесту отдаём в буферы сегментов сверщика: его rev-арифметика
	// сама различит «эффект уже в снимке» (drop) и «после снимка» (переиграть).
	private readonly Queue<(CargoEvent Event, string SegmentKey)> _heldStreamEvents = new();

	// -1 — запроса на стороже нет; иначе unscaledTime запроса (таймаут держателя)
	private float _streamHoldStartedAt = -1f;

	// Манифест может стоять за бэклогом join-replay долго (дренаж порциями);
	// 60 с — как экспирация припаркованных спавнов: дольше держать бессмысленно
	private const float StreamHoldTimeoutSeconds = 60f;

	// Порог устаревших спавнов после меченого сброса (ConveyorReset.CargoRev —
	// _nextSeqId хоста на момент FullResync): ресет идёт World-полосой
	// (приоритетная очередь), а батчи груза — низкой, и при забитой низкой
	// очереди ресет ОБГОНЯЕТ ждущие пре-ресетные батчи — их спавны применялись
	// бы ПОСЛЕ сброса грузами-призраками до выправки census (~30–45 с). Хост
	// при FullResync перевыделяет ВСЕ грузы номерами строго больше порога
	// (счётчик не сбрасывается даже между сессиями), поэтому спавн с id <=
	// порога после меченого сброса — пре-ресетный хвост. 0 — сброс без порога
	// (джойн: там порядок гарантирует replay-паркинг SendToPeerKey, старых
	// номеров в очереди нет).
	private long _resetSpawnFloorSeqId;

	// для строки здоровья хоста (FRAME FREEZE): сколько батчей ждёт применения
	internal int BacklogCount => _batchBacklog.Count;

	private int _cargoSpawnLogCounter;

	private int _cargoParkLogCounter;

	public void OnLocalDespawn(ConveyorCargo cargo)
	{
		if (cargo == null)
		{
			return;
		}
		// O(1) по обратному индексу: раньше здесь был полный проход по
		// _clientCargoes — на большом заводе O(n) на каждый съеденный груз
		if (_clientSeqIdOf.TryGetValue(cargo, out var seqId))
		{
			_clientSeqIdOf.Remove(cargo);
			_clientCargoes.Remove(seqId);
		}
	}

	public void OnClientRestoreDone()
	{
		try
		{
			// Снимок ВСЕХ грузов (мастера + слэйвы) до первого Despawn: Detach
			// промоутит NextSlave в НОВОГО мастера В ХВОСТ списка мастеров, поэтому
			// обход по заранее захваченному NextMaster пропускал промоутнутых —
			// грузы-призраки оставались живы навсегда, невидимые для census
			// (перепись и сверка считают только слеженые _clientCargoes)
			foreach (var cargo in CollectAllCargoes())
			{
				try
				{
					Manager<ConveyorCargoManager>.Current.Despawn(cargo);
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"ConveyorSync.OnClientRestoreDone failed: {ex.Message}");
				}
			}
			_clientCargoes.Clear();
			_clientSeqIdOf.Clear();
		}
		catch (Exception ex)
		{
			MpLog.Error($"OnClientRestoreDone failed: {ex.Message}");
		}
	}

	public void Handle(NetMessage msg)
	{
		try
		{
			switch (msg.Type)
			{
				case MsgType.ConveyorCargoBatch:
					HandleCargoBatch(msg);
					break;
				case MsgType.ConveyorCargoSpawned:
					if (!TryRouteCargoEvent(msg.CargoSeqId, despawn: false, msg.CargoSegmentKey ?? SegmentKeyOf(msg.CargoConnection),
						msg.CargoRev, msg.CargoItemId, msg.CargoConnection, msg.CargoPosition))
					{
						TryApplySpawn(msg);
					}
					break;
				case MsgType.ConveyorReset:
					HandleReset(msg);
					break;
				case MsgType.ConveyorCargoDespawned:
					if (!TryRouteCargoEvent(msg.CargoSeqId, despawn: true, msg.CargoSegmentKey, msg.CargoRev, 0, null, 0f))
					{
						HandleClientDespawn(msg.CargoSeqId);
					}
					break;
				case MsgType.ConveyorSegments:
					Reconciler().OnManifest(msg.WorldInstanceId, msg.SegmentKeys, msg.SegmentRevs, LocalSegmentKeys());
					// держанные события старше всего, что придёт после манифеста, —
					// обязаны встать в буферы сегментов раньше них (главный поток
					// разбирает сообщения последовательно, окна для инверсии нет)
					ReleaseHeldStreamEvents(timeout: false);
					break;
				case MsgType.ConveyorSegmentSnapshot:
					HandleSnapshotPart(msg);
					break;
				case MsgType.ConveyorCargoCensus:
					HandleCensus(msg);
					break;
			}
		}
		catch (Exception exHandle)
		{
			MpLog.Error($"ConveyorSync.Handle failed: {exHandle.Message}");
		}
	}

	// Пачка событий груза: сначала исчезновения, затем появления. Первые 32 появления
	// применяются сразу, остальные уходят в _batchBacklog.
	private void HandleCargoBatch(NetMessage msg)
	{
		if (msg.CargoBatchDespawnIds != null)
		{
			int[] cargoBatchDespawnIds = msg.CargoBatchDespawnIds;
			var despawnIndex = new DespawnBatchIndex(msg);
			foreach (int cargoSeqId in cargoBatchDespawnIds)
			{
				try
				{
					if (TryRouteCargoEvent(cargoSeqId, despawn: true,
						despawnIndex.KeyOf(cargoSeqId), despawnIndex.RevOf(cargoSeqId), 0, null, 0f))
					{
						continue;
					}
					HandleClientDespawn(cargoSeqId);
				}
				catch (Exception ex)
				{
					// клиент: один despawn из батча; перепись конвейера сойдётся
					MpLog.WorldFault("ConveyorSync.HandleCargoBatch: despawn", ex);
				}
			}
		}
		int count = msg.CargoBatchSeqIds?.Length ?? 0;
		for (int i = 0; i < count; i++)
		{
			var spawn = new NetMessage
			{
				Type = MsgType.ConveyorCargoSpawned,
				CargoSeqId = msg.CargoBatchSeqIds[i],
				CargoItemId = (msg.CargoBatchItemIds != null && i < msg.CargoBatchItemIds.Length) ? msg.CargoBatchItemIds[i] : 0,
				CargoConnection = (msg.CargoBatchConnections != null && i < msg.CargoBatchConnections.Length)
					? msg.CargoBatchConnections[i]
					: null,
				CargoPosition = (msg.CargoBatchPositions != null && i < msg.CargoBatchPositions.Length) ? msg.CargoBatchPositions[i] : 0f
			};
			string spawnKey = ((msg.CargoBatchKeys != null && i < msg.CargoBatchKeys.Length) ? msg.CargoBatchKeys[i] : null)
				?? SegmentKeyOf(spawn.CargoConnection);
			if (TryRouteCargoEvent(spawn.CargoSeqId, despawn: false, spawnKey, RevBatch(msg, i), spawn.CargoItemId,
				spawn.CargoConnection, spawn.CargoPosition))
			{
				continue;
			}
			if (i < BatchApplyInline)
			{
				try
				{
					TryApplySpawn(spawn);
				}
				catch (Exception exItem)
				{
					// клиент: один spawn из батча; перепись конвейера досчитает
					MpLog.WorldFault("ConveyorSync.HandleCargoBatch: spawn", exItem);
				}
			}
			else
			{
				_batchBacklog.Add(spawn);
				_backlogSeqIds.Add(spawn.CargoSeqId);
			}
		}
	}

	/// <summary>Полный маршрут события груза: буфер активного стрима →
	/// удержание при ожидаемом манифесте → обычный путь (возврат false).</summary>
	private bool TryRouteCargoEvent(int seqId, bool despawn, string segmentKey, long rev, int itemId,
		TrackRefDto connection, float position)
	{
		if (TryBufferSegmentEvent(seqId, despawn, segmentKey, rev, itemId, connection, position))
		{
			return true;
		}
		return TryHoldForPendingStream(seqId, despawn, segmentKey, rev, itemId, connection, position);
	}

	/// <summary>Манифест v2-стрима ещё в пути (запрос отправлен, стрим не открыт):
	/// событие может обогнать запаркованный хостом манифест. Держим его до
	/// манифеста — сверщик вернёт его в буфер сегмента, и rev-арифметика при
	/// сверке различит «эффект уже в снимке» (устаревшее — drop) и «после
	/// снимка» (переиграть). true — событие принято (отложено), обычный путь
	/// не зовётся.</summary>
	private bool TryHoldForPendingStream(int seqId, bool despawn, string segmentKey, long rev, int itemId,
		TrackRefDto connection, float position)
	{
		if (_streamHoldStartedAt < 0f || (_reconciler != null && _reconciler.StreamActive))
		{
			return false;
		}
		var held = default(CargoEvent);
		held.Despawn = despawn;
		held.SeqId = seqId;
		held.ItemId = itemId;
		held.Connection = connection;
		held.Position = position;
		held.Rev = rev;
		_heldStreamEvents.Enqueue((held, segmentKey));
		return true;
	}

	/// <summary>Манифест дошёл (или ожидание истекло): держанные события —
	/// старее всего, что придёт после, и встают в буферы сегментов раньше них.
	/// Сегмент вне открывшегося стрима (или таймаут — стрима нет) — событие
	/// живое, применяется обычным путём.</summary>
	private void ReleaseHeldStreamEvents(bool timeout)
	{
		_streamHoldStartedAt = -1f;
		while (_heldStreamEvents.Count > 0)
		{
			var (held, segmentKey) = _heldStreamEvents.Dequeue();
			if (!timeout && TryBufferSegmentEvent(held.SeqId, held.Despawn, segmentKey, held.Rev, held.ItemId,
				held.Connection, held.Position))
			{
				continue;
			}
			if (held.Despawn)
			{
				HandleClientDespawn(held.SeqId);
			}
			else
			{
				TryApplySpawn(new NetMessage
				{
					Type = MsgType.ConveyorCargoSpawned,
					CargoSeqId = held.SeqId,
					CargoItemId = held.ItemId,
					CargoConnection = held.Connection,
					CargoPosition = held.Position
				});
			}
		}
	}

	private void HandleReset(NetMessage msg)
	{
		// порог устаревших спавнов от хоста (см. _resetSpawnFloorSeqId).
		// Присваивание, а не max: немеченый сброс (джойн, CargoRev=0) осмысленно
		// гасит порог — у только что подключённого клиента пре-ресетных
		// батчей в очереди не бывает
		_resetSpawnFloorSeqId = msg?.CargoRev ?? 0;
		if (_resetSpawnFloorSeqId > 0)
		{
			MpLog.Dbg($"CONVEYOR-RECON: reset stamped with seq floor {_resetSpawnFloorSeqId} — pre-reset spawns will be dropped");
		}
		// легаси-ресинк/джойн обнуляет и сверщик —
		// буферы и ожидания стрима относятся к состоянию ДО сброса, а журнал
		// rev хоста перезапускается (FullResync -> Reset): старые события
		// больше нельзя сравнивать с новыми rev.
		_reconciler?.Reset();
		// Reset свёрщика не трогает постстримовые ожидания: частично свёрнутый
		// к моменту сброса стрим оставил бы «ожидаемую сумму снимков», с которой
		// VerifyStreamTotals ложно сверял бы только что перестроенный мир (мир-то
		// уже пуст/пересобран — сравнивать не с чем). Мир перестроен заново —
		// глушим верификацию прошлого стрима; следующий манифест сбросит отметку сам
		if (_reconciler != null)
		{
			_reconciler.LastStreamVerifiedAt = Time.unscaledTime;
		}
		// держанные события — состояние ДО сброса: хост всё перестроит заново
		_heldStreamEvents.Clear();
		_streamHoldStartedAt = -1f;
		foreach (int seqId in new List<int>(_clientCargoes.Keys))
		{
			if (_clientCargoes.TryGetValue(seqId, out var cargo))
			{
				_clientCargoes.Remove(seqId);
				if (cargo != null)
				{
					_clientSeqIdOf.Remove(cargo);
				}
				try
				{
					Manager<ConveyorCargoManager>.Current.Despawn(cargo);
				}
				catch (Exception ex)
				{
					// клиент: снос одного груза при сбросе; сброс продолжается, перепись досчитает
					MpLog.WorldFault("ConveyorSync.HandleReset: despawn", ex);
				}
			}
		}
		_parkedSpawns.Clear();
		_parkedAt.Clear();
		_parkedOrder.Clear();
		_parkedKeyOf.Clear();
		_batchBacklog.Clear();
		_backlogSeqIds.Clear();
	}

	// Сверка числа грузов с хостом. Расхождение (не чаще раза в 15 с) — запрос ресинка:
	// по сегментам (v2), а после трёх неудачных потоков — полного старого.
	private void HandleCensus(NetMessage msg)
	{
		float now = Time.unscaledTime;
		int expiredParked = 0;
		foreach (var parkedSpawn in _parkedSpawns)
		{
			if (_parkedAt.TryGetValue(parkedSpawn.Key, out var parkedSince) && now - parkedSince > 60f)
			{
				expiredParked++;
			}
		}
		if (CargoCensusMatches(msg.CargoCount, _clientCargoes.Count + (_parkedSpawns.Count - expiredParked) + _batchBacklog.Count)
			|| now < _nextCensusRequestAt)
		{
			return;
		}
		_nextCensusRequestAt = now + 15f;
		MpLog.Info(
			$"Conveyor census mismatch: host={msg.CargoCount} client={_clientCargoes.Count} (+{_parkedSpawns.Count - expiredParked} "
				+ $"waiting, {expiredParked} stuck, +{_batchBacklog.Count} backlog)");
		if (_reconciler != null && _reconciler.StreamActive)
		{
			MpLog.Dbg("Conveyor census mismatch: v2 stream already active — waiting");
			return;
		}
		// v2-запрос уже отправлен, манифест ещё в пути: хост паркует его за
		// replay-бэклогом пира (до StreamHoldTimeoutSeconds), и события груза
		// тем временем удерживаются сторожем (TryHoldForPendingStream) — в
		// подсчёт они не входят, повторный запрос манифест не ускорит, а хост
		// заново соберёт и запаркует целый multipart-стрим. Сторож гасится
		// манифестом или таймаутом (ReleaseHeldStreamEvents) — census перезапросит.
		if (_streamHoldStartedAt >= 0f)
		{
			MpLog.Dbg("Conveyor census mismatch: v2 manifest still in flight — waiting");
			return;
		}
		bool legacy = _reconciler != null && _reconciler.LegacyResyncRecommended;
		if (legacy)
		{
			MpLog.Info("Conveyor census mismatch: 3 failed v2 streams — requesting LEGACY full resync");
			_reconciler.Reset();
		}
		else
		{
			MpLog.Info("Conveyor census mismatch: requesting segment v2 resync");
			// манифест хост может запарковать за replay-бэклогом — с этого момента
			// события груза держим до него (см. TryHoldForPendingStream)
			if (_streamHoldStartedAt < 0f)
			{
				_streamHoldStartedAt = Time.unscaledTime;
			}
		}
		ModEntry.Net?.SendToHost(MpJson.Serialize(new NetMessage
		{
			Type = MsgType.ConveyorResyncRequest,
			CargoLegacyResync = legacy
		}));
	}

	// Спавн с неразрешённым соединением/предметом откладывается в парк (батчи
	// груза обгоняют применение построек): ключ зависимостей пишется для пробуждения
	// парка по постройке, повторная встреча уже припаркованного номера просит
	// восстановление пути. false — спавн не применён
	private bool ParkUnresolvedSpawn(NetMessage msg, ConveyorConnection connection, Item cargoItem)
	{
		if (_parkedSpawns.TryGetValue(msg.CargoSeqId, out var _))
		{
			if (connection == null && msg.CargoConnection != null)
			{
				RequestTrackRestoration(msg.CargoConnection);
			}
		}
		else
		{
			_parkedSpawns[msg.CargoSeqId] = msg;
			if (!_parkedOrder.Contains(msg.CargoSeqId))
			{
				_parkedOrder.Add(msg.CargoSeqId);
			}
			try
			{
				var cargoConnection = msg.CargoConnection;
				if (cargoConnection != null)
				{
					_parkedKeyOf[msg.CargoSeqId] = ModEntry.DependencyKeyOf(cargoConnection.AssetId, cargoConnection.X,
						cargoConnection.Y, cargoConnection.Z);
				}
			}
			catch (Exception ex)
			{
				// клиент: спавн груза отложен в парк — ресинк конвейеров разрулит
				MpLog.WorldFault("ConveyorSync.TryApplySpawn", ex);
			}
			_parkedAt[msg.CargoSeqId] = Time.unscaledTime;
			// массовая парка при джойне — норма (батчи груза обгоняют применение
			// построек), а Info — синхронная AutoFlush-запись в файл + Debug.Log в
			// консоль на каждую парку: гейт 1/50 как у «CARGO OK» ниже; застрявший
			// парк и так виден агрегатом экспирации (UpdateParkedSpawns)
			if (MpLog.Verbose || _cargoParkLogCounter++ % 50 == 0)
			{
				string reason = cargoItem == null ? $"item {msg.CargoItemId} unresolved" : "connection unresolved";
				var cargoRef = msg.CargoConnection;
				string cargoRefText = cargoRef != null
					? $"{cargoRef.AssetId}@{cargoRef.X},{cargoRef.Y},{cargoRef.Z}#{cargoRef.ConnectionIndex}"
					: "null";
				MpLog.Dbg($"CARGO {msg.CargoSeqId} parked ({reason}, ref={cargoRefText}) — waiting for track");
			}
		}
		return false;
	}

	// Успешный спавн груза — трассировка только verbose: Dbg пишет в файл всегда,
	// гейт 1/50 держит файл и консоль чистыми при массовом спавне
	private void LogCargoSpawn(NetMessage msg, ConveyorCargo cargo)
	{
		if (!MpLog.Verbose && _cargoSpawnLogCounter++ % 50 != 0)
		{
			return;
		}
		object positionText;
		if (cargo == null)
		{
			positionText = "?";
		}
		else
		{
			var position = cargo.transform.position;
			positionText = position.ToString("F1");
		}
		MpLog.Dbg(
			$"CARGO {msg.CargoSeqId} OK: item={msg.CargoItemId} "
				+ $"conn={msg.CargoConnection.AssetId}#{msg.CargoConnection.ConnectionIndex} pos={msg.CargoPosition:F2} "
				+ $"alive={cargo != null && cargo.gameObject != null && cargo.gameObject.activeInHierarchy} "
				+ $"world={(string)positionText}");
	}

	private bool TryApplySpawn(NetMessage msg)
	{
		// пре-ресетный хвост: батч поставлен хостом в низкую очередь ДО ресета и
		// догоняет клиента уже после сброса (ресет обогнал его World-полосой).
		// Номера <= порога у хоста больше не существуют (FullResync перевыделяет
		// все грузы) — спавн не применяется и не паркуется, иначе это груз-призрак
		// до выправки census
		if (_resetSpawnFloorSeqId > 0 && msg.CargoSeqId > 0 && msg.CargoSeqId <= _resetSpawnFloorSeqId)
		{
			return false;
		}
		var connection = ResolveConnection(msg.CargoConnection);
		var cargoItem = ResolveItem(msg.CargoItemId);
		if (connection == null || cargoItem == null)
		{
			return ParkUnresolvedSpawn(msg, connection, cargoItem);
		}

		if (_clientCargoes.TryGetValue(msg.CargoSeqId, out var _))
		{
			return true;
		}
		var cargo = Manager<ConveyorCargoManager>.Current.Spawn(cargoItem, connection, msg.CargoPosition);
		// объект мог прийти из пула игры с утёкшей старой парой (cargo, прошлый seqId):
		// груз теперь представлен новым номером — старую пару снимаем
		if (_clientSeqIdOf.TryGetValue(cargo, out var staleSeqId) && staleSeqId != msg.CargoSeqId)
		{
			_clientCargoes.Remove(staleSeqId);
		}
		_clientCargoes[msg.CargoSeqId] = cargo;
		_clientSeqIdOf[cargo] = msg.CargoSeqId;
		LogCargoSpawn(msg, cargo);
		return true;
	}

	private void HandleClientDespawn(int cargoSeqId)
	{
		if (_parkedSpawns.Remove(cargoSeqId))
		{
			_parkedAt.Remove(cargoSeqId);
			_parkedOrder.Remove(cargoSeqId);
			_parkedKeyOf.Remove(cargoSeqId);
			return;
		}
		// O(1) по индексу номеров: обычный деспавн (груз уже в мире) не сканирует
		// список вовсе; скан остаётся редкому «догоняющему» деспавну
		if (_backlogSeqIds.Contains(cargoSeqId))
		{
			for (int index = _batchBacklog.Count - 1; index >= 0; index--)
			{
				if (_batchBacklog[index] != null && _batchBacklog[index].CargoSeqId == cargoSeqId)
				{
					_batchBacklog.RemoveAt(index);
					_backlogSeqIds.Remove(cargoSeqId);
					return;
				}
			}
			// рассинхрон пары невозможен (все точки правки _batchBacklog
			// сопровождают индекс), но при аномалии восстанавливаем индекс —
			// ключ не должен зависать в множестве навсегда
			_backlogSeqIds.Remove(cargoSeqId);
		}
		if (_clientCargoes.TryGetValue(cargoSeqId, out var cargo))
		{
			_clientCargoes.Remove(cargoSeqId);
			if (cargo != null)
			{
				// снимаем и из индекса: Prefix деспавна ниже (→ OnLocalDespawn)
				// нашёл бы здесь уже пусто — как и для словаря номеров
				_clientSeqIdOf.Remove(cargo);
			}
			Manager<ConveyorCargoManager>.Current.Despawn(cargo);
		}
	}

	private void ProcessBatchBacklog()
	{
		if (_streamHoldStartedAt >= 0f && Time.unscaledTime - _streamHoldStartedAt > StreamHoldTimeoutSeconds)
		{
			// манифест так и не дошёл (потерян/мир сменился) — держать дольше
			// бессмысленно: применяем события обычным путём, census перезапросит стрим
			MpLog.Info($"CONVEYOR-RECON: no stream manifest for {StreamHoldTimeoutSeconds:F0}s — releasing held cargo events");
			ReleaseHeldStreamEvents(timeout: true);
		}
		if (_batchBacklog.Count == 0)
		{
			return;
		}
		int take = Math.Min(BatchApplyPerFrame, _batchBacklog.Count);
		for (int i = 0; i < take; i++)
		{
			var msg = _batchBacklog[i];
			try
			{
				_backlogSeqIds.Remove(msg.CargoSeqId);
				TryApplySpawn(msg);
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"CargoBacklog item failed: {ex.Message}");
			}
		}
		_batchBacklog.RemoveRange(0, take);
	}

	private void RequestTrackRestoration(TrackRefDto missingConnection)
	{
		if (missingConnection != null)
		{
			BuildingResyncRequests.Request(new BuildingRefDto
			{
				AssetId = missingConnection.AssetId,
				X = missingConnection.X,
				Y = missingConnection.Y,
				Z = missingConnection.Z,
				Rotation = missingConnection.Rotation
			}, "cargo track missing");
		}
	}

	/// <summary>Постстримовая верификация: сверивший стрим знает, сколько груза
	/// должно остаться (сумма снимков). Расхождение с фактом = движение разошло
	/// крайние сегменты/потерянные события — немедленный повторный v2-запрос
	/// (лимит частоты прежний), окно расхождения сокращается с 30с до секунд.</summary>
	private void VerifyStreamTotals()
	{
		try
		{
			var reconciler = _reconciler;
			if (reconciler == null
				|| reconciler.StreamActive
				|| reconciler.LastStreamExpectedTotal < 0
				|| reconciler.LastStreamVerifiedAt >= 0f)
			{
				return;
			}
			int expected = reconciler.LastStreamExpectedTotal;
			reconciler.LastStreamVerifiedAt = Time.unscaledTime;
			// застрявшие (>60 с, как в census) припаркованные спавны не считаем:
			// они ждут пропавшего пути, а не стрим, и экспирация вот-вот снимет их;
			// иначе верификация гнала ложные перезапросы, пока они не выметены
			float now = Time.unscaledTime;
			int expiredParked = 0;
			foreach (var parkedSpawn in _parkedSpawns)
			{
				if (_parkedAt.TryGetValue(parkedSpawn.Key, out var parkedSince) && now - parkedSince > 60f)
				{
					expiredParked++;
				}
			}
			int actual = _clientCargoes.Count + (_parkedSpawns.Count - expiredParked) + _batchBacklog.Count;
			// Д6: сумма снимков — состояние на момент снимков; события ПОСЛЕ снимка
			// (переигранные из буфера + нормальный поток) — легитимный «шум» окна.
			// Точное уравнение требует поточечного учёта событий — вместо него допуск:
			// перезапрос только при расхождении > max(5, 10%), мелочь — информационно.
			int diff = actual - expected;
			int tolerance = Math.Max(5, expected / 10);
			if (Math.Abs(diff) <= tolerance)
			{
				MpLog.Dbg($"CONVEYOR-RECON: stream verified — total {actual} vs snapshot sum {expected} (diff {diff} within {tolerance})");
				return;
			}
			MpLog.Info(
				$"CONVEYOR-RECON: stream verification mismatch: expected {expected}, actual "
					+ $"{actual} (diff {diff} > {tolerance}) — re-requesting v2");
			if (Time.unscaledTime >= _nextCensusRequestAt)
			{
				_nextCensusRequestAt = Time.unscaledTime + 15f;
				// перезапрос = новый манифест в пути: события до него — на сторож удержания
				if (_streamHoldStartedAt < 0f)
				{
					_streamHoldStartedAt = Time.unscaledTime;
				}
				ModEntry.Net?.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.ConveyorResyncRequest,
					CargoLegacyResync = false
				}));
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"VerifyStreamTotals failed: {ex.Message}");
		}
	}

	public void UpdateCensus(NetSession net)
	{
		if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience() || Time.unscaledTime < _nextCensusBroadcastAt)
		{
			return;
		}
		_nextCensusBroadcastAt = Time.unscaledTime + 30f;
		try
		{
			net.BroadcastLow(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.ConveyorCargoCensus,
				CargoCount = _hostIds.Count
			}));
		}
		catch (Exception ex)
		{
			MpLog.Error($"Conveyor census failed: {ex.Message}");
		}
	}

	public void ClearClient()
	{
		_reconciler?.Reset();
		// Despawn синхронно удаляет записи из _clientCargoes через Harmony-Prefix
		// (ConveyorCargoManager_Despawn_Patch → OnLocalDespawn): перечисление живого
		// словаря падало InvalidOperationException и вылетало в Deinitialize, минуя
		// Net.Stop() и UnpatchAll. Идём по снимку значений (паттерн HandleReset).
		// Мир уже разбирается, и часть грузов игра удалила сама: одна строка на всех, а не на каждый
		int gone = 0;
		string lastError = null;
		foreach (var clientCargo in _clientCargoes.Values.ToArray())
		{
			try
			{
				Manager<ConveyorCargoManager>.Current.Despawn(clientCargo);
			}
			catch (Exception exDespawn)
			{
				gone++;
				lastError = exDespawn.Message;
			}
		}
		if (gone > 0)
		{
			MpLog.Dbg($"ClearClient: {gone} cargo(s) were already gone ({lastError})");
		}
		_clientCargoes.Clear();
		_clientSeqIdOf.Clear();
		_parkedSpawns.Clear();
		_parkedAt.Clear();
		_parkedOrder.Clear();
		_parkedKeyOf.Clear();
		_batchBacklog.Clear();
		_backlogSeqIds.Clear();
		_heldStreamEvents.Clear();
		_streamHoldStartedAt = -1f;
		// порог устаревших спавнов относится к сессии: у СЛЕДУЮЩЕГО хоста
		// _nextSeqId может быть меньше старого порога — не гасить его = молча
		// терять свежие спавны новой сессии
		_resetSpawnFloorSeqId = 0;
	}
}
