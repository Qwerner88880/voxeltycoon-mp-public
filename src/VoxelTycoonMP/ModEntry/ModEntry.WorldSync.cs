using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Сверка мира хост ↔ клиент по зонам (замена «хеш всех зданий раз в 30 с + полный список при
// расхождении»). Хост раз в секунду (только при изменении) шлёт сердцебиение: корень зон и
// число зданий. Клиент, если расхождение держится, а корень хоста не меняется (операции не в
// пути), просит вектор зон (~6 КБ), находит расходящиеся зоны и запрашивает ключи только их.
// Лечение: недостающее — запрос состояния у хоста, лишнее — снос после второго подтверждения.
public partial class ModEntry
{
	private const float BeatIntervalSeconds = 1f;

	private const float BeatKeepaliveSeconds = 15f;

	private const float DivergenceConfirmSeconds = 3f;

	private const float HostRootStableSeconds = 2f;

	private const int MaxZonesPerRequest = 16;

	private const int MaxDifferingZonesBeforeFullList = 48;

	private const int KeysPerMessage = 500;

	// ---- хост ----
	private static float _lastWorldBeatAt;

	private static float _lastWorldBeatSentAt;

	private static readonly Dictionary<int, WorldZones.Acc> _hostZones = new();

	private static long _hostZoneRoot;

	private static int _hostZoneCount;

	private static long _zonesWorldSeq = -1;

	private static int _zonesBuildingCount = -1;

	private static long _zonesEnds;

	private static long _beatRoot;

	private static int _beatCount = -1;

	private static string _beatFingerprint;

	private static void RefreshHostZones(bool force)
	{
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		bool changed = force || _zonesWorldSeq != OperationStreams.WorldSeq || _zonesBuildingCount != buildings.Count;
		if (!changed)
		{
			return;
		}
		WorldZones.Scan(_hostZones, out ulong root, out int count);
		_hostZoneRoot = unchecked((long)root);
		_hostZoneCount = count;
		_zonesWorldSeq = OperationStreams.WorldSeq;
		_zonesBuildingCount = buildings.Count;
		_zonesEnds = StateFingerprint.CountEnds();
	}

	private static NetMessage BuildWorldBeat(string fingerprint)
	{
		return new NetMessage
		{
			Type = MsgType.BuildingFleet,
			WorldSeq = OperationStreams.WorldSeq,
			ZoneRoot = _hostZoneRoot,
			// ChunkIndex не заполняется: короткая форма (BuildingRefs == null) уходит в
			// OnHostWorldBeat раньше чанкового аккумулятора и читает только ZoneRoot/ChunkCount
			ChunkCount = _hostZoneCount,
			WorldInstanceId = MultiplayerState.WorldInstanceId,
			CaptureSeq = StaleGuard.NextOutgoing(),
			StateFingerprint = fingerprint
		};
	}

	private static void TickWorldHeartbeatHost()
	{
		try
		{
			var net = Net;
			if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience())
			{
				return;
			}
			float now = Time.unscaledTime;
			WorldSyncStats.LogSummaryIfDue(now, isHost: true);
			if (now - _lastWorldBeatAt < BeatIntervalSeconds)
			{
				return;
			}
			_lastWorldBeatAt = now;
			RefreshHostZones(force: false);
			string fingerprint = StateFingerprint.Serialize(StateFingerprint.ComputeWith(_zonesEnds));
			bool changed = _hostZoneRoot != _beatRoot || _hostZoneCount != _beatCount || fingerprint != _beatFingerprint;
			bool keepalive = now - _lastWorldBeatSentAt >= BeatKeepaliveSeconds;
			if (!changed && !keepalive)
			{
				return;
			}
			_beatRoot = _hostZoneRoot;
			_beatCount = _hostZoneCount;
			_beatFingerprint = fingerprint;
			_lastWorldBeatSentAt = now;
			net.BroadcastLow(MpJson.Serialize(BuildWorldBeat(fingerprint)));
			WorldSyncStats.BeatsSent++;
			MpLog.Dbg($"WORLD-BEAT: root={_hostZoneRoot} count={_hostZoneCount} seq={OperationStreams.WorldSeq} state=[{fingerprint}]");
		}
		catch (Exception ex)
		{
			MpLog.Error($"TickWorldHeartbeatHost failed: {ex.Message}");
		}
	}

	/// <summary>Хост: свежему клиенту сразу текущее сердцебиение (иначе в тихом мире он бы не
	/// знал корень хоста до следующего изменения).</summary>
	internal static void SendWorldBeatTo(int peerKey)
	{
		try
		{
			var net = Net;
			if (net == null || !net.IsActive || !net.IsHost)
			{
				return;
			}
			RefreshHostZones(force: true);
			string fingerprint = StateFingerprint.Serialize(StateFingerprint.ComputeWith(_zonesEnds));
			NetSession.SendToPeerKey(peerKey, MpJson.Serialize(BuildWorldBeat(fingerprint)));
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendWorldBeatTo failed: {ex.Message}");
		}
	}

	// MsgType.BuildingZonesRequest
	private void HandleCase_BuildingZonesRequest(NetMessage msg, int senderPeerKey)
	{
		if (!Net.IsHost)
		{
			return;
		}
		try
		{
			bool vector = msg.ZoneMode == 0;
			int kind = vector ? HostRequestThrottle.ZoneVector : HostRequestThrottle.ZoneKeys;
			if (!HostRequestThrottle.Allow(senderPeerKey, kind, vector ? 2f : 1f))
			{
				return;
			}
			RefreshHostZones(force: true);
			if (vector)
			{
				var keys = new List<int>(_hostZones.Keys);
				keys.Sort();
				var sums = new long[keys.Count];
				var counts = new int[keys.Count];
				for (int i = 0; i < keys.Count; i++)
				{
					var acc = _hostZones[keys[i]];
					sums[i] = unchecked((long)acc.Sum);
					counts[i] = acc.Count;
				}
				NetSession.SendToPeerKey(senderPeerKey, MpJson.Serialize(new NetMessage
				{
					Type = MsgType.BuildingZones,
					ZoneMode = 0,
					WorldSeq = OperationStreams.WorldSeq,
					ZoneRoot = _hostZoneRoot,
					ChunkCount = _hostZoneCount,
					ZoneKeys = keys.ToArray(),
					ZoneSums = sums,
					ZoneCounts = counts
				}));
				return;
			}
			if (msg.ZoneKeys == null || msg.ZoneKeys.Length == 0)
			{
				return;
			}
			if (msg.ZoneKeys.Length > MaxZonesPerRequest)
			{
				MpLog.Info($"WORLD-SYNC: peer {senderPeerKey} ZoneKeys {msg.ZoneKeys.Length} > {MaxZonesPerRequest} — rejected");
				return;
			}
			var wanted = new HashSet<int>();
			for (int i = 0; i < msg.ZoneKeys.Length; i++)
			{
				wanted.Add(msg.ZoneKeys[i]);
			}
			var allKeys = WorldZones.KeysInZones(wanted);
			int total = Math.Max(1, (allKeys.Count + KeysPerMessage - 1) / KeysPerMessage);
			long seq = OperationStreams.WorldSeq;
			var zoneList = new List<int>(wanted).ToArray();
			// Сериализация и отправка — фоновым потоком с паузами, как флит-стрим
			// (StreamBuildingFleetChunks): потолок батча — 16 зон × 500 ключей ≈ 33 JSON по
			// ~10 КБ одним кадром, слишком большой всплеск для главного потока. Ключи и seq
			// снимка собираются здесь (проход по миру — только главный поток); порядок и
			// содержимое сообщений не меняются — клиентский аккумулятор (OnZoneKeys) собирает
			// чанки независимо от пауз.
			var net = Net;
			var streamThread = new Thread(() =>
			{
				try
				{
					for (int chunk = 0; chunk < total; chunk++)
					{
						var peer = HostPeerRegistry.Find(senderPeerKey);
						if (peer == null)
						{
							MpLog.Info($"WORLD-SYNC: peer {senderPeerKey} ушёл — ключи зон прерваны на чанке {chunk}");
							return;
						}
						int from = chunk * KeysPerMessage;
						int length = Math.Max(0, Math.Min(KeysPerMessage, allKeys.Count - from));
						string json = MpJson.Serialize(new NetMessage
						{
							Type = MsgType.BuildingZones,
							ZoneMode = 1,
							WorldSeq = seq,
							ZoneKeys = zoneList,
							BuildingRefs = allKeys.GetRange(from, length).ToArray(),
							ChunkIndex = chunk,
							ChunkCount = total
						});
						// Чанк — не подтверждение операции: из фона готовому пиру (replay пуст) —
						// напрямую мимо op-буфера, иначе он захватывался бы чужой операцией и
						// выбрасывался при её неудаче; недоготовому — как раньше, в replay-очередь
						if (peer.Phase == HostPeerPhase.Ready && peer.Replay.IsEmpty)
						{
							net.SendToPeer(senderPeerKey, json);
						}
						else
						{
							NetSession.SendToPeerKey(senderPeerKey, json);
						}
						Thread.Sleep(5);
					}
					MpLog.Info($"WORLD-SYNC: sent {allKeys.Count} key(s) of {wanted.Count} zone(s) to peer {senderPeerKey}");
				}
				catch (Exception exStream)
				{
					MpLog.Error($"Zone keys stream failed: {exStream.Message}");
				}
			})
			{
				IsBackground = true,
				Name = "VTMP-ZoneKeysStream"
			};
			streamThread.Start();
		}
		catch (Exception ex)
		{
			MpLog.Error($"HandleCase_BuildingZonesRequest failed: {ex.Message}");
		}
	}

	// гость: пути, которые хост отдал городу, а локально они ещё ничьи
	private readonly HashSet<Building> _hostCityTracks = new();

	internal static HashSet<Building> HostCityTracks => _instance?._hostCityTracks;

	internal static void MarkHostCityTrack(Building track) => _instance?.RememberHostCityTrack(track);

	private void RememberHostCityTrack(Building track)
	{
		// переход куска к городу не меняет счётчик зданий: без этого корень гостя остался бы старым
		if (_hostCityTracks.Add(track))
		{
			_localScanBuildingCount = -1;
		}
	}

	internal static void ResetWorldSyncState()
	{
		_lastWorldBeatAt = 0f;
		_lastWorldBeatSentAt = 0f;
		_hostZones.Clear();
		_hostZoneRoot = 0;
		_hostZoneCount = 0;
		_zonesWorldSeq = -1;
		_zonesBuildingCount = -1;
		_zonesEnds = 0;
		_beatRoot = 0;
		_beatCount = -1;
		_beatFingerprint = null;
		_hostBeatRoot = 0;
		_hostBeatCount = -1;
		_hostBeatChangedAt = 0f;
		_divergentSince = -1f;
		_lastVectorRequestAt = -100f;
		_lastKeysRequestAt = -100f;
		_lastFullFallbackAt = -100f;
		_lastWorldEvalAt = 0f;
		_lastLocalScanAt = -100f;
		_localScanWorldSeq = -1;
		_localScanBuildingCount = -1;
		_localZones.Clear();
		_backoffSeconds = 5f;
		_lastDiffSignature = null;
		_sameDiffRounds = 0;
		_zoneKeyAccumulator = null;
		_zoneKeyExpectedChunk = 0;
		_extraFirstSeenAt.Clear();
		WorldSyncStats.Reset();
		HostCityTracks?.Clear();
	}

	// ---- клиент ----
	private static long _hostBeatRoot;

	private static int _hostBeatCount = -1;

	private static float _hostBeatChangedAt;

	private static float _divergentSince = -1f;

	private static float _lastVectorRequestAt = -100f;

	private static float _lastKeysRequestAt = -100f;

	private static float _lastFullFallbackAt = -100f;

	private static float _lastWorldEvalAt;

	private static float _lastLocalScanAt = -100f;

	private static long _localScanWorldSeq = -1;

	private static int _localScanBuildingCount = -1;

	private static ulong _localRoot;

	private static int _localCount;

	private static readonly Dictionary<int, WorldZones.Acc> _localZones = new();

	private static float _backoffSeconds = 5f;

	private static string _lastDiffSignature;

	private static int _sameDiffRounds;

	private static HashSet<string> _zoneKeyAccumulator;

	private static int _zoneKeyExpectedChunk;

	private static readonly Dictionary<string, float> _extraFirstSeenAt = new();

	/// <summary>Приём сердцебиения хоста (короткая форма BuildingFleet).</summary>
	private static void OnHostWorldBeat(NetMessage msg)
	{
		WorldSyncStats.BeatsReceived++;
		if (msg.ZoneRoot != _hostBeatRoot || msg.ChunkCount != _hostBeatCount)
		{
			_hostBeatChangedAt = Time.unscaledTime;
		}
		_hostBeatRoot = msg.ZoneRoot;
		_hostBeatCount = msg.ChunkCount;
		_fleetSnapshotWorldSeq = msg.WorldSeq;
		EvaluateWorldSync(force: true);
		CompareStateFingerprint(msg);
	}

	private static void TickWorldSyncClient()
	{
		var net = Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			return;
		}
		float now = Time.unscaledTime;
		WorldSyncStats.LogSummaryIfDue(now, isHost: false);
		if (_hostBeatCount < 0 || now - _lastWorldEvalAt < 1f)
		{
			return;
		}
		EvaluateWorldSync(force: false);
	}

	private static void RefreshLocalZones(bool force)
	{
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		float now = Time.unscaledTime;
		bool changed = force
			|| _localScanBuildingCount != buildings.Count
			|| _localScanWorldSeq != MultiplayerState.ClientWorldSeq
			|| now - _lastLocalScanAt >= 5f;
		if (!changed)
		{
			return;
		}
		WorldZones.Scan(_localZones, out _localRoot, out _localCount);
		_lastLocalScanAt = now;
		_localScanBuildingCount = buildings.Count;
		_localScanWorldSeq = MultiplayerState.ClientWorldSeq;
	}

	private static void EvaluateWorldSync(bool force)
	{
		try
		{
			var net = Net;
			float now = Time.unscaledTime;
			_lastWorldEvalAt = now;
			if (net == null || !net.IsActive || net.IsHost || _hostBeatCount < 0 || WorldRecovery.ClientApplyBroken)
			{
				return;
			}
			RefreshLocalZones(force);
			bool equal = unchecked((long)_localRoot) == _hostBeatRoot && _localCount == _hostBeatCount;
			if (equal)
			{
				if (_divergentSince >= 0f)
				{
					WorldSyncStats.Recoveries++;
					MpLog.Info($"WORLD-SYNC: in sync again after {now - _divergentSince:0.#}s ({_localCount} buildings)");
				}
				_divergentSince = -1f;
				_sameDiffRounds = 0;
				_backoffSeconds = 5f;
				_lastDiffSignature = null;
				WorldSyncStats.Diverged = false;
				WorldSyncStats.Stuck = false;
				WorldSyncStats.DifferingZones = 0;
				return;
			}
			if (_divergentSince < 0f)
			{
				_divergentSince = now;
				WorldSyncStats.Mismatches++;
			}
			// «в пути»: расхождение должно продержаться, а корень хоста — перестать меняться;
			// собственные неподтверждённые стройки и отложенные подтверждения тоже ждём
			if (now - _divergentSince < DivergenceConfirmSeconds || now - _hostBeatChangedAt < HostRootStableSeconds)
			{
				return;
			}
			if (_deferredConfirmations.Count > 0 || PendingCommands.HasPendingBuildKeys())
			{
				return;
			}
			WorldSyncStats.Diverged = true;
			if (now - _lastVectorRequestAt < _backoffSeconds)
			{
				return;
			}
			_lastVectorRequestAt = now;
			WorldSyncStats.VectorRequests++;
			MpLog.Info($"WORLD-SYNC: diverged local={unchecked((long)_localRoot)}/{_localCount} host={_hostBeatRoot}/{_hostBeatCount} "
				+ "- requesting zone vector");
			net.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.BuildingZonesRequest,
				ZoneMode = 0
			}));
		}
		catch (Exception ex)
		{
			MpLog.Error($"EvaluateWorldSync failed: {ex.Message}");
		}
	}

	// MsgType.BuildingZones
	private void HandleCase_BuildingZones(NetMessage msg, int senderPeerKey)
	{
		try
		{
			if (Net.IsHost)
			{
				return;
			}
			if (msg.ZoneMode == 0)
			{
				OnZoneVector(msg);
			}
			else
			{
				OnZoneKeys(msg);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"HandleCase_BuildingZones failed: {ex.Message}");
		}
	}

	private void OnZoneVector(NetMessage msg)
	{
		if (msg.ZoneKeys == null || msg.ZoneSums == null || msg.ZoneCounts == null
			|| msg.ZoneKeys.Length != msg.ZoneSums.Length || msg.ZoneKeys.Length != msg.ZoneCounts.Length)
		{
			return;
		}
		RefreshLocalZones(force: true);
		var host = new Dictionary<int, WorldZones.Acc>();
		for (int i = 0; i < msg.ZoneKeys.Length; i++)
		{
			host[msg.ZoneKeys[i]] = new WorldZones.Acc { Sum = unchecked((ulong)msg.ZoneSums[i]), Count = msg.ZoneCounts[i] };
		}
		var differing = new List<int>();
		foreach (var pair in host)
		{
			if (!_localZones.TryGetValue(pair.Key, out var mine) || mine.Sum != pair.Value.Sum || mine.Count != pair.Value.Count)
			{
				differing.Add(pair.Key);
			}
		}
		foreach (var pair in _localZones)
		{
			if (!host.ContainsKey(pair.Key))
			{
				differing.Add(pair.Key);
			}
		}
		differing.Sort();
		WorldSyncStats.DifferingZones = differing.Count;
		if (differing.Count == 0)
		{
			// корни разошлись между запросом и ответом — зоны уже совпали
			WorldSyncStats.Diverged = false;
			return;
		}
		string signature = string.Join(",", differing);
		_sameDiffRounds = signature == _lastDiffSignature ? _sameDiffRounds + 1 : 0;
		_lastDiffSignature = signature;
		if (_sameDiffRounds >= 3)
		{
			_backoffSeconds = Math.Min(60f, _backoffSeconds * 2f);
			if (!WorldSyncStats.Stuck)
			{
				WorldSyncStats.Stuck = true;
				MpLog.Error($"WORLD-SYNC STUCK: zones [{DescribeZones(differing)}] differ after {_sameDiffRounds} reconcile rounds "
					+ $"(retry every {_backoffSeconds:0}s)");
			}
		}
		MpLog.Info($"WORLD-SYNC: {differing.Count} zone(s) differ: {DescribeZones(differing)}");
		if (differing.Count > MaxDifferingZonesBeforeFullList)
		{
			float now = Time.unscaledTime;
			if (now - _lastFullFallbackAt >= 60f)
			{
				_lastFullFallbackAt = now;
				WorldSyncStats.FullFallbacks++;
				MpLog.Info($"WORLD-SYNC: too many zones differ ({differing.Count}) — requesting the full list");
				Net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.BuildingResyncRequest,
					ChunkIndex = 0
				}));
			}
			return;
		}
		RequestZoneKeys(differing);
	}

	private static string DescribeZones(List<int> zones)
	{
		var parts = new List<string>();
		for (int i = 0; i < zones.Count && i < 8; i++)
		{
			var coords = WorldZones.ZoneCoords(zones[i]);
			parts.Add($"({coords.ZoneX * WorldZones.ZoneSize},{coords.ZoneZ * WorldZones.ZoneSize})");
		}
		return string.Join(" ", parts) + (zones.Count > 8 ? $" +{zones.Count - 8}" : "");
	}

	private static void RequestZoneKeys(List<int> zones)
	{
		float now = Time.unscaledTime;
		if (now - _lastKeysRequestAt < 1f)
		{
			return;
		}
		_lastKeysRequestAt = now;
		var batch = zones.Count <= MaxZonesPerRequest ? zones : zones.GetRange(0, MaxZonesPerRequest);
		WorldSyncStats.ZoneKeyRequests++;
		Net.SendToHost(MpJson.Serialize(new NetMessage
		{
			Type = MsgType.BuildingZonesRequest,
			ZoneMode = 1,
			ZoneKeys = batch.ToArray()
		}));
	}

	private void OnZoneKeys(NetMessage msg)
	{
		if (msg.BuildingRefs == null || msg.ZoneKeys == null)
		{
			return;
		}
		if (msg.ChunkIndex == 0)
		{
			_zoneKeyAccumulator = new HashSet<string>();
			_zoneKeyExpectedChunk = 0;
		}
		if (_zoneKeyAccumulator == null || msg.ChunkIndex != _zoneKeyExpectedChunk)
		{
			return;
		}
		for (int i = 0; i < msg.BuildingRefs.Length; i++)
		{
			_zoneKeyAccumulator.Add(msg.BuildingRefs[i]);
		}
		_zoneKeyExpectedChunk = msg.ChunkIndex + 1;
		if (msg.ChunkIndex + 1 < msg.ChunkCount)
		{
			return;
		}
		var hostKeys = _zoneKeyAccumulator;
		_zoneKeyAccumulator = null;
		_fleetSnapshotWorldSeq = msg.WorldSeq;
		ReconcileZones(new HashSet<int>(msg.ZoneKeys), hostKeys);
	}

	private void ReconcileZones(HashSet<int> zones, HashSet<string> hostKeys)
	{
		float now = Time.unscaledTime;
		var pendingKeys = PendingCommands.PendingBuildKeys(_fleetSnapshotWorldSeq);
		var localBuildings = LazyManager<BuildingManager>.Current.GetAll();
		var localKeys = new HashSet<string>();
		var cityKeys = WorldZones.TakeCityKeys(hostKeys);
		var toRemove = new List<Building>();
		var toRemoveKeys = new List<string>();
		var seenNow = new HashSet<string>();
		int localTotal = 0;
		for (int i = 0; i < localBuildings.Count; i++)
		{
			var local = localBuildings[i];
			if (!WorldZones.IsTracked(local) || WorldZones.TakenByHostCity(local, cityKeys))
			{
				continue;
			}
			localTotal++;
			if (!zones.Contains(WorldZones.ZoneKey(local.Position.X, local.Position.Z)))
			{
				continue;
			}
			string localKey = WorldZones.StringKey(local);
			localKeys.Add(localKey);
			if (hostKeys.Contains(localKey) || pendingKeys.Contains(localKey))
			{
				continue;
			}
			if (local is Track && KnownWithOtherRotation(local, hostKeys, pendingKeys))
			{
				continue;
			}
			_buildingRemovalAttempts.TryGetValue(localKey, out var attempts);
			if (attempts >= 3 || TouchedAfterFleetSnapshot(localKey))
			{
				continue;
			}
			// два подтверждения подряд: впервые увидели «лишнее» — запоминаем, сносим при втором
			seenNow.Add(localKey);
			if (_extraFirstSeenAt.TryGetValue(localKey, out float firstSeen) && now - firstSeen >= DivergenceConfirmSeconds)
			{
				toRemove.Add(local);
				toRemoveKeys.Add(localKey);
			}
			else if (!_extraFirstSeenAt.ContainsKey(localKey))
			{
				_extraFirstSeenAt[localKey] = now;
			}
		}
		var stale = new List<string>();
		foreach (var pair in _extraFirstSeenAt)
		{
			if (!seenNow.Contains(pair.Key))
			{
				stale.Add(pair.Key);
			}
		}
		foreach (string key in stale)
		{
			_extraFirstSeenAt.Remove(key);
		}
		WorldSyncStats.ZonesReconciled += zones.Count;
		int missing = 0;
		foreach (string hostKey in hostKeys)
		{
			if (!localKeys.Contains(hostKey))
			{
				missing++;
			}
		}
		MpLog.Info($"WORLD-SYNC: reconcile {zones.Count} zone(s): host={hostKeys.Count} local={localKeys.Count} "
			+ $"missing={missing} extra={seenNow.Count} (remove now {toRemove.Count})");
		if (toRemove.Count > 0)
		{
			WorldSyncStats.Removed += toRemove.Count;
			if (!RemoveBuildingsAbsentAtHost(toRemove, toRemoveKeys, localTotal, hostKeys.Count))
			{
				return;
			}
		}
		if (missing > 0)
		{
			WorldSyncStats.MissingRequested += missing;
		}
		RequestMissingHostBuildings(hostKeys, localKeys);
	}
}
