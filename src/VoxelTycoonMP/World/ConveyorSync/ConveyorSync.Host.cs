using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;
// Грузы на конвейерах, хост: рассылка появлений и исчезновений пачками, снимки сегментов, начальная выгрузка новому игроку.
public partial class ConveyorSync
{
	private int _nextSeqId;

	private readonly List<NetMessage> _pending = new();

	private readonly List<NetMessage> _pendingDespawns = new();

	// размер пачки деспавнов во FlushHost: деспавн-запись компактнее спавн-записи
	// (~20Б против ~52Б в CargoBatchBinary.Pack), поэтому пачка крупнее спавн-пачки
	// (CargoBatchSize)
	private const int DespawnBatchSize = 256;

	// события грузов копятся и уходят не чаще ~10 раз в секунду реального времени:
	// на высокой скорости игры появлений/исчезновений в секунду кратно больше, и
	// покадровая отправка загружала канал и клиента. Порядок сохраняется: спавны
	// уходят раньше деспавнов одного окна, окна строго упорядочены
	private const float FlushIntervalSeconds = 0.1f;

	private float _lastFlushAt;

	public static bool SuppressRestore;

	private bool _resyncMode;

	private bool _overflowed;

	private bool _flushCompleted;

	// rev на сегмент (хост) + сверщик состава (клиент)
	private readonly SegmentRevJournal _segRev = new();

	private int _nextSnapshotStreamId;

	public void OnHostSpawn(ConveyorCargo cargo, Item item, ConveyorConnection connection, float position, NetSession net)
	{
		if (SuppressRestore || net == null || !net.IsActive || !net.IsHost || !net.HasAudience() || cargo == null)
		{
			return;
		}
		try
		{
			if (_pending.Count >= MaxEventsPerTick && !_resyncMode)
			{
				if (!_overflowed)
				{
					_overflowed = true;
					MpLog.Info($"ConveyorSync: spawn overflow (>={MaxEventsPerTick} between flushes) — full resync queued");
				}
				return;
			}
			int seqId = ++_nextSeqId;
			var trackRef = TrackRefOf(connection);
			if (trackRef != null)
			{
				// регистрируем только грузы с резолвящимся путём: не резолвящийся не
				// попадает ни в события, ни в v2-снимки, но учитывался в census
				// (CargoCount=_hostIds.Count) — перепись не сходилась вечно и циклически
				// перезапрашивала ресинк
				_hostIds[cargo] = seqId;
				string spawnKey = null;
				try
				{
					spawnKey = SegmentKeyOf(trackRef);
				}
				catch (Exception exKey)
				{
					MpLog.Dbg($"ConveyorSync.OnHostSpawn: SegmentKeyOf failed: {exKey.Message}");
				}
				_pending.Add(new NetMessage
				{
					Type = MsgType.ConveyorCargoSpawned,
					CargoSeqId = seqId,
					CargoItemId = item.AssetId,
					CargoConnection = trackRef,
					CargoPosition = position,
					// как у деспавнов: без ревизии (rev=0) реплей v2-стрима отбрасывает
					// спавны фильтром Rev <= SnapshotRev — груз, появившийся после
					// снятия снапшота, молча пропадал на клиенте до цензуса
					CargoSegmentKey = spawnKey,
					CargoRev = spawnKey != null ? _segRev.Next(spawnKey) : 0
				});
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ConveyorSync.OnHostSpawn failed: {ex.Message}");
		}
	}

	public void OnHostDespawn(ConveyorCargo cargo, NetSession net)
	{
		if (SuppressRestore || cargo == null)
		{
			return;
		}
		try
		{
			bool known = _hostIds.TryGetValue(cargo, out var seqId);
			if (known)
			{
				_hostIds.Remove(cargo);
			}
			if (known && net != null && net.IsActive && net.IsHost && net.HasAudience())
			{
				string despawnKey = null;
				try
				{
					despawnKey = SegmentKeyOf(TrackRefOf(cargo.Connection));
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"ConveyorSync.OnHostDespawn: SegmentKeyOf failed: {ex.Message}");
				}
				_pendingDespawns.Add(new NetMessage
				{
					Type = MsgType.ConveyorCargoDespawned,
					CargoSeqId = seqId,
					CargoSegmentKey = despawnKey,
					CargoRev = despawnKey != null ? _segRev.Next(despawnKey) : 0
				});
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ConveyorSync.OnHostDespawn failed: {ex.Message}");
		}
	}

	/// <summary>ресинк по запросу пира. Легаси-флаг — прежний
	/// FullResync (аварийный путь после 3 неудачных v2-стримов); иначе сегментный
	/// v2-стрим: манифест (сегменты+rev) → multipart-снимки каждого сегмента.</summary>
	public void HandleResyncRequest(NetSession net, int peerKey, bool legacy)
	{
		if (net == null || !net.IsActive || !net.IsHost)
		{
			return;
		}
		if (legacy)
		{
			MpLog.Info($"CONVEYOR-RECON: peer {peerKey} requested LEGACY full resync");
			FullResync(net);
			return;
		}
		try
		{
			var cargoesBySegment = GroupCargoesBySegment();
			string worldId = MultiplayerState.WorldInstanceId;
			string[] segmentKeys = new string[cargoesBySegment.Count];
			long[] segmentRevs = new long[cargoesBySegment.Count];
			int index = 0;
			foreach (var segment in cargoesBySegment)
			{
				segmentKeys[index] = segment.Key;
				segmentRevs[index] = _segRev.Peek(segment.Key);
				index++;
			}
			NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
			{
				Type = MsgType.ConveyorSegments,
				WorldInstanceId = worldId,
				SegmentKeys = segmentKeys,
				SegmentRevs = segmentRevs
			}));
			int snapshotId = ++_nextSnapshotStreamId;
			foreach (var segmentEntry in cargoesBySegment)
			{
				SendSegmentSnapshot(peerKey, worldId, snapshotId, segmentEntry.Key, segmentEntry.Value);
			}
			MpLog.Info($"CONVEYOR-RECON: v2 stream sent to peer {peerKey}: {cargoesBySegment.Count} segment(s), {_hostIds.Count} cargo");
		}
		catch (Exception ex)
		{
			MpLog.Error($"HandleResyncRequest v2 failed: {ex.Message}");
			FullResync(net);
		}
	}

	// Все грузы на конвейерах, сгруппированные по сегменту; грузу без номера выдаётся новый.
	private Dictionary<string, List<ConveyorCargo>> GroupCargoesBySegment()
	{
		var cargoesBySegment = new Dictionary<string, List<ConveyorCargo>>();
		foreach (var cargo in CollectAllCargoes())
		{
			try
			{
				if (cargo == null)
				{
					continue;
				}
				var trackRef = TrackRefOf(cargo.Connection);
				if (trackRef == null)
				{
					continue;
				}
				if (!_hostIds.TryGetValue(cargo, out var seqId))
				{
					seqId = ++_nextSeqId;
					_hostIds[cargo] = seqId;
				}
				string segmentKey = SegmentKeyOf(trackRef);
				if (!cargoesBySegment.TryGetValue(segmentKey, out var bucket))
				{
					bucket = new List<ConveyorCargo>();
					cargoesBySegment[segmentKey] = bucket;
				}
				bucket.Add(cargo);
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"ConveyorSync.GroupCargoesBySegment failed: {ex.Message}");
			}
		}
		return cargoesBySegment;
	}

	// Снимок одного сегмента частями по 128 грузов; у последней части IsFinal.
	private void SendSegmentSnapshot(int peerKey, string worldId, int snapshotId, string segmentKey, List<ConveyorCargo> cargoes)
	{
		int partCount = Math.Max(1, (cargoes.Count + (CargoBatchSize - 1)) / CargoBatchSize);
		for (int i = 0; i < partCount; i++)
		{
			int offset = i * CargoBatchSize;
			int partSize = Math.Min(CargoBatchSize, cargoes.Count - offset);
			int[] seqIds = new int[partSize];
			int[] itemIds = new int[partSize];
			float[] positions = new float[partSize];
			var connections = new TrackRefDto[partSize];
			for (int j = 0; j < partSize; j++)
			{
				var cargo = cargoes[offset + j];
				seqIds[j] = _hostIds.TryGetValue(cargo, out var hostId) ? hostId : 0;
				itemIds[j] = cargo.Item?.AssetId ?? 0;
				positions[j] = cargo.ConnectionPosition;
				connections[j] = TrackRefOf(cargo.Connection);
			}
			NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
			{
				Type = MsgType.ConveyorSegmentSnapshot,
				WorldInstanceId = worldId,
				SnapshotId = snapshotId,
				CargoSegmentKey = segmentKey,
				PartIndex = i,
				IsFinal = i == partCount - 1,
				CargoRev = _segRev.Peek(segmentKey),
				CargoBatchSeqIds = seqIds,
				CargoBatchItemIds = itemIds,
				CargoBatchPositions = positions,
				CargoBatchConnections = connections
			}));
		}
	}

	public void FullResync(NetSession net)
	{
		try
		{
			// Штамп порога устаревших спавнов: ресет идёт World-полосой
			// (приоритетная очередь), а батчи груза — низкой, и при забитой
			// низкой очереди ресет ОБГОНЯЕТ ждущие пре-ресетные батчи — их спавны
			// применялись бы на клиенте ПОСЛЕ сброса грузами-призраками. Ниже все
			// грузы перевыделяются номерами СТРОГО больше CargoRev (счётчик _nextSeqId
			// монотонный), поэтому клиент после меченого сброса отбрасывает спавны
			// с id <= CargoRev как пре-ресетный хвост (0 = сброс без порога)
			net?.Broadcast(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.ConveyorReset,
				CargoRev = _nextSeqId
			}));
			_resyncMode = true;
			_pending.Clear();
			_pendingDespawns.Clear();
			_hostIds.Clear();
			_segRev.Reset();
			foreach (var cargo in CollectAllCargoes())
			{
				try
				{
					var cargoItem = cargo.Item;
					var connection = cargo.Connection;
					float connectionPosition = cargo.ConnectionPosition;
					if (cargoItem != null && connection != null)
					{
						OnHostSpawn(cargo, cargoItem, connection, connectionPosition, net);
					}
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"ConveyorSync.FullResync failed: {ex.Message}");
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"FullResync failed: {ex.Message}");
		}
		finally
		{
			_resyncMode = false;
		}
	}

	// Хост: отправить накопленные появления и исчезновения грузов пачками фиксированного размера,
	// не чаще FlushIntervalSeconds реального времени (события между флешами копятся по порядку).
	public void FlushHost(NetSession net)
	{
		if (_pending.Count == 0 && _pendingDespawns.Count == 0)
		{
			return;
		}
		float now = Time.unscaledTime;
		if (now - _lastFlushAt < FlushIntervalSeconds)
		{
			return;
		}
		_lastFlushAt = now;
		_flushCompleted = false;
		try
		{
			for (int i = 0; i < _pending.Count; i += CargoBatchSize)
			{
				SendSpawnBatch(net, i, Math.Min(CargoBatchSize, _pending.Count - i));
			}
			for (int i = 0; i < _pendingDespawns.Count; i += DespawnBatchSize)
			{
				SendDespawnBatch(net, i, Math.Min(DespawnBatchSize, _pendingDespawns.Count - i));
			}
			_flushCompleted = true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"ConveyorSync.FlushHost failed: {ex.Message}");
		}
		finally
		{
			// при исключении посреди цикла недоставленное СОХРАНЯЕМ для ретрая
			// (раньше чистилось безусловно — потеря до 30с census-окна)
			if (_flushCompleted)
			{
				_pendingDespawns.Clear();
				_pending.Clear();
			}
		}
		if (_overflowed && net != null && net.IsActive && net.IsHost && net.HasAudience())
		{
			_overflowed = false;
			FullResync(net);
		}
	}

	// Этап «идеал»-B: бинарный батч (без JSON-обёртки, ~50Б/запись);
	// JSON — фолбэк, если запись не пакуется (ключ сегмента длиннее 255).
	private void SendSpawnBatch(NetSession net, int start, int batchSize)
	{
		var binaryEntries = new CargoBatchBinary.SpawnEntry[batchSize];
		for (int i = 0; i < batchSize; i++)
		{
			var spawn = _pending[start + i];
			binaryEntries[i] = new CargoBatchBinary.SpawnEntry
			{
				SeqId = spawn.CargoSeqId,
				ItemId = spawn.CargoItemId,
				Position = spawn.CargoPosition,
				Connection = spawn.CargoConnection,
				SegmentKey = spawn.CargoSegmentKey ?? "",
				Rev = spawn.CargoRev
			};
		}
		if (CargoBatchBinary.CanPack(binaryEntries, null))
		{
			net.BroadcastCargoBinary(CargoBatchBinary.Pack(binaryEntries, null));
			return;
		}
		// JSON-фолбэк: шесть массивов сообщения строим только здесь — при удачной
		// бинарной упаковке (обычный путь) они не нужны и раньше уходили в мусор
		// в покадровом флаше; ключ берём из _pending как есть (null остаётся null —
		// клиент при null пересчитает ключ сам, а "" уже означает «без сегмента»)
		int[] seqIds = new int[batchSize];
		int[] itemIds = new int[batchSize];
		var connections = new TrackRefDto[batchSize];
		float[] positions = new float[batchSize];
		long[] revs = new long[batchSize];
		string[] segmentKeys = new string[batchSize];
		for (int i = 0; i < batchSize; i++)
		{
			var spawn = _pending[start + i];
			seqIds[i] = spawn.CargoSeqId;
			itemIds[i] = spawn.CargoItemId;
			connections[i] = spawn.CargoConnection;
			positions[i] = spawn.CargoPosition;
			revs[i] = spawn.CargoRev;
			segmentKeys[i] = spawn.CargoSegmentKey;
		}
		net.BroadcastLow(MpJson.Serialize(new NetMessage
		{
			Type = MsgType.ConveyorCargoBatch,
			CargoBatchSeqIds = seqIds,
			CargoBatchItemIds = itemIds,
			CargoBatchConnections = connections,
			CargoBatchPositions = positions,
			CargoBatchRevs = revs,
			CargoBatchKeys = segmentKeys
		}));
	}

	private void SendDespawnBatch(NetSession net, int start, int batchSize)
	{
		var binaryEntries = new CargoBatchBinary.DespawnEntry[batchSize];
		for (int i = 0; i < batchSize; i++)
		{
			binaryEntries[i] = new CargoBatchBinary.DespawnEntry
			{
				SeqId = _pendingDespawns[start + i].CargoSeqId,
				SegmentKey = _pendingDespawns[start + i].CargoSegmentKey ?? "",
				Rev = _pendingDespawns[start + i].CargoRev
			};
		}
		if (CargoBatchBinary.CanPack(null, binaryEntries))
		{
			net.BroadcastCargoBinary(CargoBatchBinary.Pack(null, binaryEntries));
			return;
		}
		// JSON-фолбэк: как в SendSpawnBatch, массивы строим только здесь;
		// ключ из _pendingDespawns как есть — null остаётся null для клиента
		int[] despawnIds = new int[batchSize];
		string[] segmentKeys = new string[batchSize];
		long[] revs = new long[batchSize];
		for (int i = 0; i < batchSize; i++)
		{
			despawnIds[i] = _pendingDespawns[start + i].CargoSeqId;
			segmentKeys[i] = _pendingDespawns[start + i].CargoSegmentKey;
			revs[i] = _pendingDespawns[start + i].CargoRev;
		}
		net.BroadcastLow(MpJson.Serialize(new NetMessage
		{
			Type = MsgType.ConveyorCargoBatch,
			CargoBatchDespawnIds = despawnIds,
			CargoBatchDespawnKeys = segmentKeys,
			CargoBatchDespawnRevs = revs
		}));
	}

	public void ClearHost()
	{
		_segRev.Reset();
		_hostIds.Clear();
		_pending.Clear();
		_pendingDespawns.Clear();
		// сессионные флаги не должны тянуться в новую сессию: хвостовой _overflowed
		// навязал бы лишний FullResync на первом непустом флаше. _nextSeqId и
		// _nextSnapshotStreamId сознательно НЕ сбрасываем — монотонность id между
		// сессиями (защита от коллизий с зависшими клиентскими записями)
		_overflowed = false;
		_flushCompleted = false;
	}

	public void SendInitialToPeer(NetSession net, int peerKey)
	{
		if (net == null || !net.IsActive || !net.IsHost || peerKey == 0)
		{
			return;
		}
		try
		{
			NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
			{
				Type = MsgType.ConveyorReset
			}));
			var seqIds = new List<int>();
			var itemIds = new List<int>();
			var connections = new List<TrackRefDto>();
			var positions = new List<float>();
			foreach (var cargo in CollectAllCargoes())
			{
				try
				{
					if (cargo == null)
					{
						continue;
					}
					var trackRef = TrackRefOf(cargo.Connection);
					if (trackRef == null)
					{
						// нерезолвящийся груз НЕ регистрируем в _hostIds: раньше он
						// получал seqId, но не отправлялся — census клиента вечно
						// расходился с хостом и циклически перезапрашивал ресинк (M-92)
						continue;
					}
					if (!_hostIds.TryGetValue(cargo, out var seqId))
					{
						seqId = ++_nextSeqId;
						_hostIds[cargo] = seqId;
					}
					seqIds.Add(seqId);
					itemIds.Add(cargo.Item?.AssetId ?? 0);
					connections.Add(trackRef);
					positions.Add(cargo.ConnectionPosition);
					if (seqIds.Count >= 128)
					{
						SendInitialBatchToPeer(net, peerKey, seqIds, itemIds, connections, positions);
						seqIds.Clear();
						itemIds.Clear();
						connections.Clear();
						positions.Clear();
					}
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"ConveyorSync.SendInitialToPeer failed: {ex.Message}");
				}
			}
			if (seqIds.Count > 0)
			{
				SendInitialBatchToPeer(net, peerKey, seqIds, itemIds, connections, positions);
			}
			MpLog.Info($"Conveyor initial state sent to peer {peerKey} ({_hostIds.Count} tracked cargos)");
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendInitialToPeer failed: {ex.Message}");
		}
	}

	private void SendInitialBatchToPeer(NetSession net, int peerKey, List<int> seqIds,
		List<int> itemIds, List<TrackRefDto> conns, List<float> positions)
	{
		NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
		{
			Type = MsgType.ConveyorCargoBatch,
			CargoBatchSeqIds = seqIds.ToArray(),
			CargoBatchItemIds = itemIds.ToArray(),
			CargoBatchConnections = conns.ToArray(),
			CargoBatchPositions = positions.ToArray()
		}));
	}
}
