using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Синхронизация грузов на конвейерах: общее состояние, ключи сегментов, сверка состава сегмента со снимком хоста.
public partial class ConveyorSync
{
	private const int MaxEventsPerTick = 400;

	private const int CargoBatchSize = 128;

	private readonly Dictionary<ConveyorCargo, int> _hostIds = new();

	private readonly Dictionary<int, ConveyorCargo> _clientCargoes = new();

	private readonly Dictionary<int, NetMessage> _parkedSpawns = new();

	private readonly Dictionary<int, float> _parkedAt = new();

	private readonly List<int> _parkedOrder = new();

	private readonly Dictionary<int, string> _parkedKeyOf = new();

	private const int BatchApplyPerFrame = 96;

	private const int BatchApplyInline = 32;

	private static readonly FieldInfo FirstMasterField = typeof(ConveyorCargoManager).GetField("FirstMaster",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo NextMasterField = typeof(ConveyorCargo).GetField("NextMaster", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo NextSlaveField = typeof(ConveyorCargo).GetField("NextSlave", BindingFlags.Instance | BindingFlags.NonPublic);

	private CargoSegmentReconciler _reconciler;

	private static string SegmentKeyOf(TrackRefDto trackRef)
	{
		return trackRef != null ? ModEntry.DependencyKeyOf(trackRef.AssetId, trackRef.X, trackRef.Y, trackRef.Z) : null;
	}

	/// <summary>Перепись состава: счётчики сняты в разные моменты (хост шлёт её
	/// низкой полосой, клиент параллельно живёт своей симуляцией конвейеров),
	/// поэтому 1–10% груза законно «в пути». Точное равенство гнало полный
	/// сегментный ресинк каждые 30 с вечно (живой прогон late8, 13.12: клиент
	/// всегда на 5–41 груз больше хоста при 350–570, после каждого ресинка снова).
	/// Допуск тот же, что у постстримовой VerifyStreamTotals: max(5, 10%).</summary>
	public static bool CargoCensusMatches(int hostCount, int clientCount)
	{
		return Math.Abs(clientCount - hostCount) <= Math.Max(5, hostCount / 10);
	}

	/// <summary>ключ сегмента напрямую из соединения — без промежуточных
	/// BuildingRefDto/TrackRefDto (поля те же, что копирует BuildCapture.RefOf,
	/// Rotation/ConnectionIndex в ключ не входят). Локальные перечисления
	/// (LocalCargoIdsOnSegment/LocalSegmentKeys) обходят все клиентские грузы,
	/// и DTO на каждый оставляли S×N мусора одним стримом сверщику.</summary>
	private static string SegmentKeyOf(ConveyorConnection connection)
	{
		try
		{
			var track = connection?.Track;
			if (track == null)
			{
				return null;
			}
			return ModEntry.DependencyKeyOf(track.AssetId, track.Position.X, track.Position.Y, track.Position.Z);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ConveyorSync.SegmentKeyOf", swallowed);
			return null;
		}
	}

	/// <summary>сверщик (клиент). Создаётся лениво; делегаты замыкаются
	/// на локальные операции спавна/деспавна — ядро остаётся headless-тестируемым.</summary>
	private CargoSegmentReconciler Reconciler()
	{
		_reconciler ??= new CargoSegmentReconciler(() => Time.unscaledTime, LocalCargoIdsOnSegment, HandleClientDespawn, e =>
			{
				TryApplySpawn(new NetMessage
				{
					Type = MsgType.ConveyorCargoSpawned,
					CargoSeqId = e.SeqId,
					CargoItemId = e.ItemId,
					CargoConnection = e.Connection,
					CargoPosition = e.Position
				});
			}, ev =>
			{
				if (ev.Despawn)
				{
					HandleClientDespawn(ev.SeqId);
				}
				else
				{
					TryApplySpawn(new NetMessage
					{
						Type = MsgType.ConveyorCargoSpawned,
						CargoSeqId = ev.SeqId,
						CargoItemId = ev.ItemId,
						CargoConnection = ev.Connection,
						CargoPosition = ev.Position
					});
				}
		}, MpLog.Info, (segmentKey, snapshotCount, streamStartedAt) =>
		{
			// Д4 (закрыт): сегмент свёркан пустым — припаркованные ДО начала стрима спавны
			// этого сегмента ждут того, чего у хоста нет: снимаем парк. Свежие
			// (запаркованные после начала стрима) — пост-снапшотные: пустой снимок их не
			// описывает, раньше они терялись до следующего census (15-30 с)
			if (snapshotCount != 0 || _parkedKeyOf.Count == 0)
			{
				return;
			}
			List<int> expired = null;
			foreach (var parked in _parkedKeyOf)
			{
				if (string.Equals(parked.Value, segmentKey, StringComparison.Ordinal)
					&& _parkedAt.TryGetValue(parked.Key, out var parkedAt)
					&& parkedAt <= streamStartedAt)
				{
					expired ??= new List<int>();
					expired.Add(parked.Key);
				}
			}
			if (expired == null)
			{
				return;
			}
			foreach (int cargoId in expired)
			{
				_parkedSpawns.Remove(cargoId);
				_parkedAt.Remove(cargoId);
				_parkedOrder.Remove(cargoId);
				_parkedKeyOf.Remove(cargoId);
			}
			MpLog.Dbg($"CONVEYOR-RECON: dropped {expired.Count} parked spawn(s) of emptied segment");
			});
		return _reconciler;
	}

	private List<int> LocalCargoIdsOnSegment(string segmentKey)
	{
		List<int> ids = null;
		foreach (var clientCargo in _clientCargoes)
		{
			try
			{
				var cargo = clientCargo.Value;
				if (cargo == null)
				{
					continue;
				}
				string cargoSegmentKey = SegmentKeyOf(cargo.Connection);
				if (cargoSegmentKey != null && string.Equals(cargoSegmentKey, segmentKey, StringComparison.Ordinal))
				{
					ids ??= new List<int>();
					ids.Add(clientCargo.Key);
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"ConveyorSync.LocalCargoIdsOnSegment failed: {ex.Message}");
			}
		}
		return ids;
	}

	private List<string> LocalSegmentKeys()
	{
		var keys = new HashSet<string>();
		foreach (var clientCargo in _clientCargoes)
		{
			try
			{
				if (clientCargo.Value == null)
				{
					continue;
				}
				string segmentKey = SegmentKeyOf(clientCargo.Value.Connection);
				if (!string.IsNullOrEmpty(segmentKey))
				{
					keys.Add(segmentKey);
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"ConveyorSync.LocalSegmentKeys failed: {ex.Message}");
			}
		}
		foreach (string parkedKey in _parkedKeyOf.Values)
		{
			if (!string.IsNullOrEmpty(parkedKey))
			{
				keys.Add(parkedKey);
			}
		}
		return new List<string>(keys);
	}

	/// <summary>перехват события сверщиком. true — событие уходит в буфер
	/// сегмента (снимок в полёте), обычный путь не зовётся.</summary>
	private bool TryBufferSegmentEvent(int seqId, bool despawn, string segmentKey,
		long rev, int itemId, TrackRefDto connection, float position)
	{
		if (_reconciler == null || string.IsNullOrEmpty(segmentKey))
		{
			return false;
		}
		CargoEvent ev = default;
		ev.Despawn = despawn;
		ev.SeqId = seqId;
		ev.ItemId = itemId;
		ev.Connection = connection;
		ev.Position = position;
		ev.Rev = rev;
		return _reconciler.OnEvent(segmentKey, ev);
	}

	private static long RevBatch(NetMessage msg, int index)
	{
		return (msg.CargoBatchRevs != null && index < msg.CargoBatchRevs.Length) ? msg.CargoBatchRevs[index] : 0;
	}

	/// <summary>Индекс деспавн-батча (Д5 самопроверки): строится ОДИН раз на
	/// батч — поиск ключа/rev по id за O(1) вместо Array.IndexOf на каждый элемент.</summary>
	private sealed class DespawnBatchIndex
	{
		private readonly NetMessage _msg;

		private readonly Dictionary<int, int> _bySeqId;

		public DespawnBatchIndex(NetMessage msg)
		{
			_msg = msg;
			_bySeqId = new Dictionary<int, int>();
			int[] cargoBatchDespawnIds = _msg.CargoBatchDespawnIds;
			if (cargoBatchDespawnIds != null)
			{
				for (int i = 0; i < cargoBatchDespawnIds.Length; i++)
				{
					_bySeqId[cargoBatchDespawnIds[i]] = i;
				}
			}
		}

		public string KeyOf(int seqId)
		{
			return (_bySeqId.TryGetValue(seqId, out int index)
				&& _msg.CargoBatchDespawnKeys != null
				&& index < _msg.CargoBatchDespawnKeys.Length)
				? _msg.CargoBatchDespawnKeys[index]
				: null;
		}

		public long RevOf(int seqId)
		{
			return (_bySeqId.TryGetValue(seqId, out int index)
				&& _msg.CargoBatchDespawnRevs != null
				&& index < _msg.CargoBatchDespawnRevs.Length)
				? _msg.CargoBatchDespawnRevs[index]
				: 0;
		}
	}

	private void HandleSnapshotPart(NetMessage msg)
	{
		if (_reconciler == null)
		{
			// манифест потерялся/ещё не пришёл: не молчим — census перезапросит стрим
			MpLog.Info("CONVEYOR-RECON: snapshot part before manifest — dropped, census will retry");
			return;
		}
		int count = msg.CargoBatchSeqIds?.Length ?? 0;
		var entries = new List<CargoSnapshotAssembler.Entry>(count);
		for (int i = 0; i < count; i++)
		{
			entries.Add(new CargoSnapshotAssembler.Entry
			{
				SeqId = msg.CargoBatchSeqIds[i],
				ItemId = (msg.CargoBatchItemIds != null && i < msg.CargoBatchItemIds.Length) ? msg.CargoBatchItemIds[i] : 0,
				Position = (msg.CargoBatchPositions != null && i < msg.CargoBatchPositions.Length) ? msg.CargoBatchPositions[i] : 0f,
				Connection = (msg.CargoBatchConnections != null && i < msg.CargoBatchConnections.Length)
					? msg.CargoBatchConnections[i]
					: null
			});
		}
		_reconciler.OnSnapshotPart(msg.WorldInstanceId, msg.CargoSegmentKey,
			msg.SnapshotId, msg.PartIndex, msg.IsFinal, msg.CargoRev, entries);
	}

	private long _byKeyWakeups;

	public long ByKeyWakeups => _byKeyWakeups;

	private static ConveyorCargo FirstCargo()
	{
		if (FirstMasterField == null)
		{
			return null;
		}
		object first = FirstMasterField.GetValue(Manager<ConveyorCargoManager>.Current);
		return first as ConveyorCargo;
	}

	private static ConveyorCargo NextCargo(ConveyorCargo cargo)
	{
		if (cargo == null)
		{
			return null;
		}
		if (NextMasterField == null)
		{
			return null;
		}
		object next = NextMasterField.GetValue(cargo);
		return next as ConveyorCargo;
	}

	private static ConveyorCargo NextSlave(ConveyorCargo cargo)
	{
		if (cargo == null)
		{
			return null;
		}
		if (NextSlaveField == null)
		{
			return null;
		}
		object next = NextSlaveField.GetValue(cargo);
		return next as ConveyorCargo;
	}

	private static List<ConveyorCargo> CollectAllCargoes()
	{
		var cargoes = new List<ConveyorCargo>();
		var master = FirstCargo();
		while (master != null)
		{
			cargoes.Add(master);
			var slave = NextSlave(master);
			while (slave != null)
			{
				cargoes.Add(slave);
				slave = NextSlave(slave);
			}
			master = NextCargo(master);
		}
		return cargoes;
	}

	private static TrackRefDto TrackRefOf(ConveyorConnection connection)
	{
		try
		{
			if ((connection?.Track) == null)
			{
				return null;
			}
			var buildingRef = BuildCapture.RefOf(connection.Track);
			return new TrackRefDto
			{
				AssetId = buildingRef.AssetId,
				X = buildingRef.X,
				Y = buildingRef.Y,
				Z = buildingRef.Z,
				Rotation = buildingRef.Rotation,
				Shape = buildingRef.Shape,
				ConnectionIndex = connection.Index
			};
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ConveyorSync.TrackRefOf", swallowed);
			return null;
		}
	}

	private static ConveyorConnection ResolveConnection(TrackRefDto connectionRef)
	{
		if (connectionRef == null)
		{
			return null;
		}
		var building = BuildCapture.FindByRef(new BuildingRefDto
		{
			AssetId = connectionRef.AssetId,
			X = connectionRef.X,
			Y = connectionRef.Y,
			Z = connectionRef.Z,
			Rotation = connectionRef.Rotation,
			Shape = connectionRef.Shape
		});
		var track = building as Track;
		if (track == null)
		{
			return null;
		}
		try
		{
			var connection = track.GetConnection(connectionRef.ConnectionIndex);
			return connection as ConveyorConnection;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ConveyorSync.ResolveConnection", swallowed);
			return null;
		}
	}

	private static Item ResolveItem(int itemId)
	{
		try
		{
			return Manager<AssetLibrary>.Current.TryGet(itemId, out Item cargoItem) ? cargoItem : null;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ConveyorSync.ResolveItem", swallowed);
			return null;
		}
	}
}
