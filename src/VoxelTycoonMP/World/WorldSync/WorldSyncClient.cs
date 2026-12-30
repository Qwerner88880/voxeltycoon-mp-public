using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

/// <summary>Сверка построек, сторона гостя. Если расхождение с сердцебиением хоста держится, а корень хоста
/// не меняется (операции не в пути), гость просит вектор зон, находит расходящиеся и запрашивает ключи
/// только их. Недостающее запрашивается у хоста, лишнее сносится после второго подтверждения.</summary>
internal static class WorldSyncClient
{
	private const float DivergenceConfirmSeconds = 3f;

	private const float HostRootStableSeconds = 2f;

	private const int MaxDifferingZonesBeforeFullList = 48;

	private sealed class State
	{
		public HashSet<string> FleetChunkAccumulator;

		public int FleetExpectedChunk;

		public int FleetTotalChunks;

		public float FleetLastChunkAt = -999f;

		public readonly Dictionary<string, int> BuildingRemovalAttempts = new();

		// гость: пути, которые хост отдал городу, а локально они ещё ничьи
		public readonly HashSet<Building> HostCityTracks = new();

		public long HostBeatRoot;

		public int HostBeatCount = -1;

		public float HostBeatChangedAt;

		public float DivergentSince = -1f;

		public float LastVectorRequestAt = -100f;

		public float LastKeysRequestAt = -100f;

		public float LastFullFallbackAt = -100f;

		public float LastWorldEvalAt;

		public float LastLocalScanAt = -100f;

		public long LocalScanWorldSeq = -1;

		public int LocalScanBuildingCount = -1;

		public ulong LocalRoot;

		public int LocalCount;

		public readonly Dictionary<int, WorldZones.Acc> LocalZones = new();

		public float BackoffSeconds = 5f;

		public string LastDiffSignature;

		public int SameDiffRounds;

		public HashSet<string> ZoneKeyAccumulator;

		public int ZoneKeyExpectedChunk;

		public readonly Dictionary<string, float> ExtraFirstSeenAt = new();

		// seq последнего снимка флита — граница свежести фильтра FRESHNESS (TouchedAfterFleetSnapshot)
		public long FleetSnapshotWorldSeq;

		public float LastMissingBuildRequestAt = -10f;

		// Момент последнего чанка k>0, пришедшего при закрытом аккумуляторе: потеряно начало
		// стрима (чанк 0) либо это хвост старого стрима. Кормит вторую ветку TickFleetChunkStall:
		// без метки потеря ПЕРВОГО чанка не детектировалась вовсе — expected/total оставались 0,
		// аккумулятор null, резюм не уходил, сверка ждала зонного фолбэка с минутным бэкоффом (F4).
		// -999 — пропуска начала не зафиксировано.
		public float FleetFirstChunkMissAt = -999f;
	}

	private static readonly WorldSessionData<State> World = new();

	internal static void Reset()
	{
		World.Reset();
	}

	/// <summary>Пути, которые хост отдал городу, а локально они ещё ничьи.</summary>
	internal static bool IsHostCityTrack(Building track)
	{
		return World.Current.HostCityTracks.Contains(track);
	}

	internal static void MarkHostCityTrack(Building track)
	{
		// переход куска к городу не меняет счётчик зданий: без этого корень гостя остался бы старым
		if (World.Current.HostCityTracks.Add(track))
		{
			World.Current.LocalScanBuildingCount = -1;
		}
	}

	/// <summary>Приём сердцебиения хоста (короткая форма BuildingFleet).</summary>
	private static void OnHostBeat(NetMessage msg)
	{
		WorldSyncStats.Current.BeatsReceived++;
		if (msg.ZoneRoot != World.Current.HostBeatRoot || msg.ChunkCount != World.Current.HostBeatCount)
		{
			World.Current.HostBeatChangedAt = Time.unscaledTime;
		}
		World.Current.HostBeatRoot = msg.ZoneRoot;
		World.Current.HostBeatCount = msg.ChunkCount;
		World.Current.FleetSnapshotWorldSeq = msg.WorldSeq;
		Evaluate(force: true);
		StateHeal.Compare(msg);
	}

	internal static void Tick()
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			return;
		}
		float now = Time.unscaledTime;
		WorldSyncStats.LogSummaryIfDue(now, isHost: false);
		if (World.Current.HostBeatCount < 0 || now - World.Current.LastWorldEvalAt < 1f)
		{
			return;
		}
		Evaluate(force: false);
	}

	private static void RefreshZones(bool force)
	{
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		float now = Time.unscaledTime;
		bool changed = force
			|| World.Current.LocalScanBuildingCount != buildings.Count
			|| World.Current.LocalScanWorldSeq != MultiplayerState.ClientWorldSeq
			|| now - World.Current.LastLocalScanAt >= 5f;
		if (!changed)
		{
			return;
		}
		WorldZones.Scan(World.Current.LocalZones, out World.Current.LocalRoot, out World.Current.LocalCount);
		World.Current.LastLocalScanAt = now;
		World.Current.LocalScanBuildingCount = buildings.Count;
		World.Current.LocalScanWorldSeq = MultiplayerState.ClientWorldSeq;
	}

	private static void Evaluate(bool force)
	{
		try
		{
			var net = ModEntry.Net;
			float now = Time.unscaledTime;
			World.Current.LastWorldEvalAt = now;
			if (net == null || !net.IsActive || net.IsHost || World.Current.HostBeatCount < 0 || WorldRecovery.ClientApplyBroken)
			{
				return;
			}
			RefreshZones(force);
			bool equal = unchecked((long)World.Current.LocalRoot) == World.Current.HostBeatRoot && World.Current.LocalCount == World.Current.HostBeatCount;
			if (equal)
			{
				if (World.Current.DivergentSince >= 0f)
				{
					WorldSyncStats.Current.Recoveries++;
					MpLog.Info($"WORLD-SYNC: in sync again after {now - World.Current.DivergentSince:0.#}s ({World.Current.LocalCount} buildings)");
				}
				World.Current.DivergentSince = -1f;
				World.Current.SameDiffRounds = 0;
				World.Current.BackoffSeconds = 5f;
				World.Current.LastDiffSignature = null;
				WorldSyncStats.Current.Diverged = false;
				WorldSyncStats.Current.Stuck = false;
				WorldSyncStats.Current.DifferingZones = 0;
				return;
			}
			if (World.Current.DivergentSince < 0f)
			{
				World.Current.DivergentSince = now;
				WorldSyncStats.Current.Mismatches++;
			}
			// «в пути»: расхождение должно продержаться, а корень хоста — перестать меняться;
			// собственные неподтверждённые стройки и отложенные подтверждения тоже ждём
			if (now - World.Current.DivergentSince < DivergenceConfirmSeconds || now - World.Current.HostBeatChangedAt < HostRootStableSeconds)
			{
				return;
			}
			if (ModEntry._deferredConfirmations.Count > 0 || PendingCommands.HasPendingBuildKeys())
			{
				return;
			}
			WorldSyncStats.Current.Diverged = true;
			if (now - World.Current.LastVectorRequestAt < World.Current.BackoffSeconds)
			{
				return;
			}
			World.Current.LastVectorRequestAt = now;
			WorldSyncStats.Current.VectorRequests++;
			MpLog.Info($"WORLD-SYNC: diverged local={unchecked((long)World.Current.LocalRoot)}/{World.Current.LocalCount} host={World.Current.HostBeatRoot}/{World.Current.HostBeatCount} "
				+ "- requesting zone vector");
			net.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.BuildingZonesRequest,
				ZoneMode = 0
			}));
		}
		catch (Exception ex)
		{
			MpLog.Error($"WorldSyncClient.Evaluate failed: {ex.Message}");
		}
	}

	// MsgType.BuildingZones
	internal static void OnZones(NetMessage msg, int senderPeerKey)
	{
		try
		{
			if (ModEntry.Net.IsHost)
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
			MpLog.Error($"WorldSyncClient.OnZones failed: {ex.Message}");
		}
	}

	private static void OnZoneVector(NetMessage msg)
	{
		if (msg.ZoneKeys == null || msg.ZoneSums == null || msg.ZoneCounts == null
			|| msg.ZoneKeys.Length != msg.ZoneSums.Length || msg.ZoneKeys.Length != msg.ZoneCounts.Length)
		{
			return;
		}
		RefreshZones(force: true);
		var host = new Dictionary<int, WorldZones.Acc>();
		for (int i = 0; i < msg.ZoneKeys.Length; i++)
		{
			host[msg.ZoneKeys[i]] = new WorldZones.Acc { Sum = unchecked((ulong)msg.ZoneSums[i]), Count = msg.ZoneCounts[i] };
		}
		var differing = new List<int>();
		foreach (var pair in host)
		{
			if (!World.Current.LocalZones.TryGetValue(pair.Key, out var mine) || mine.Sum != pair.Value.Sum || mine.Count != pair.Value.Count)
			{
				differing.Add(pair.Key);
			}
		}
		foreach (var pair in World.Current.LocalZones)
		{
			if (!host.ContainsKey(pair.Key))
			{
				differing.Add(pair.Key);
			}
		}
		differing.Sort();
		WorldSyncStats.Current.DifferingZones = differing.Count;
		if (differing.Count == 0)
		{
			// корни разошлись между запросом и ответом — зоны уже совпали
			WorldSyncStats.Current.Diverged = false;
			return;
		}
		string signature = string.Join(",", differing);
		World.Current.SameDiffRounds = signature == World.Current.LastDiffSignature ? World.Current.SameDiffRounds + 1 : 0;
		World.Current.LastDiffSignature = signature;
		if (World.Current.SameDiffRounds >= 3)
		{
			World.Current.BackoffSeconds = Math.Min(60f, World.Current.BackoffSeconds * 2f);
			if (!WorldSyncStats.Current.Stuck)
			{
				WorldSyncStats.Current.Stuck = true;
				MpLog.Error($"WORLD-SYNC STUCK: zones [{DescribeZones(differing)}] differ after {World.Current.SameDiffRounds} reconcile rounds "
					+ $"(retry every {World.Current.BackoffSeconds:0}s)");
			}
		}
		MpLog.Info($"WORLD-SYNC: {differing.Count} zone(s) differ: {DescribeZones(differing)}");
		if (differing.Count > MaxDifferingZonesBeforeFullList)
		{
			float now = Time.unscaledTime;
			if (now - World.Current.LastFullFallbackAt >= 60f)
			{
				World.Current.LastFullFallbackAt = now;
				WorldSyncStats.Current.FullFallbacks++;
				MpLog.Info($"WORLD-SYNC: too many zones differ ({differing.Count}) — requesting the full list");
				ModEntry.Net.SendToHost(MpJson.Serialize(new NetMessage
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
		if (now - World.Current.LastKeysRequestAt < 1f)
		{
			return;
		}
		World.Current.LastKeysRequestAt = now;
		var batch = zones.Count <= WorldSyncHost.MaxZonesPerRequest ? zones : zones.GetRange(0, WorldSyncHost.MaxZonesPerRequest);
		WorldSyncStats.Current.ZoneKeyRequests++;
		ModEntry.Net.SendToHost(MpJson.Serialize(new NetMessage
		{
			Type = MsgType.BuildingZonesRequest,
			ZoneMode = 1,
			ZoneKeys = batch.ToArray()
		}));
	}

	private static void OnZoneKeys(NetMessage msg)
	{
		if (msg.BuildingRefs == null || msg.ZoneKeys == null)
		{
			return;
		}
		if (msg.ChunkIndex == 0)
		{
			World.Current.ZoneKeyAccumulator = new HashSet<string>();
			World.Current.ZoneKeyExpectedChunk = 0;
		}
		if (World.Current.ZoneKeyAccumulator == null || msg.ChunkIndex != World.Current.ZoneKeyExpectedChunk)
		{
			return;
		}
		for (int i = 0; i < msg.BuildingRefs.Length; i++)
		{
			World.Current.ZoneKeyAccumulator.Add(msg.BuildingRefs[i]);
		}
		World.Current.ZoneKeyExpectedChunk = msg.ChunkIndex + 1;
		if (msg.ChunkIndex + 1 < msg.ChunkCount)
		{
			return;
		}
		var hostKeys = World.Current.ZoneKeyAccumulator;
		World.Current.ZoneKeyAccumulator = null;
		World.Current.FleetSnapshotWorldSeq = msg.WorldSeq;
		ReconcileZones(new HashSet<int>(msg.ZoneKeys), hostKeys);
	}

	private static void ReconcileZones(HashSet<int> zones, HashSet<string> hostKeys)
	{
		float now = Time.unscaledTime;
		var pendingKeys = PendingCommands.PendingBuildKeys(World.Current.FleetSnapshotWorldSeq);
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
			World.Current.BuildingRemovalAttempts.TryGetValue(localKey, out var attempts);
			if (attempts >= 3 || TouchedAfterFleetSnapshot(localKey))
			{
				continue;
			}
			// два подтверждения подряд: впервые увидели «лишнее» — запоминаем, сносим при втором
			seenNow.Add(localKey);
			if (World.Current.ExtraFirstSeenAt.TryGetValue(localKey, out float firstSeen) && now - firstSeen >= DivergenceConfirmSeconds)
			{
				toRemove.Add(local);
				toRemoveKeys.Add(localKey);
			}
			else if (!World.Current.ExtraFirstSeenAt.ContainsKey(localKey))
			{
				World.Current.ExtraFirstSeenAt[localKey] = now;
			}
		}
		var stale = new List<string>();
		foreach (var pair in World.Current.ExtraFirstSeenAt)
		{
			if (!seenNow.Contains(pair.Key))
			{
				stale.Add(pair.Key);
			}
		}
		foreach (string key in stale)
		{
			World.Current.ExtraFirstSeenAt.Remove(key);
		}
		WorldSyncStats.Current.ZonesReconciled += zones.Count;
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
			WorldSyncStats.Current.Removed += toRemove.Count;
			if (!RemoveBuildingsAbsentAtHost(toRemove, toRemoveKeys, localTotal, hostKeys.Count))
			{
				return;
			}
		}
		if (missing > 0)
		{
			WorldSyncStats.Current.MissingRequested += missing;
		}
		RequestMissingHostBuildings(hostKeys, localKeys);
	}

	internal static void TickFleetChunkStall()
	{
		try
		{
			if (World.Current.FleetChunkAccumulator != null
				&& World.Current.FleetExpectedChunk > 0
				&& World.Current.FleetExpectedChunk < World.Current.FleetTotalChunks
				&& Time.unscaledTime - World.Current.FleetLastChunkAt >= 10f)
			{
				World.Current.FleetLastChunkAt = Time.unscaledTime;
				MpLog.Info($"BuildingFleet stream stall на чанке {World.Current.FleetExpectedChunk}/{World.Current.FleetTotalChunks} — резюм");
				ModEntry.Net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.BuildingResyncRequest,
					ChunkIndex = World.Current.FleetExpectedChunk
				}));
			}
			else if (World.Current.FleetFirstChunkMissAt > 0f
				&& Time.unscaledTime - World.Current.FleetFirstChunkMissAt >= 10f)
			{
				// Слепая зона ветки выше: чанк 0 потерян — аккумулятор не открыт,
				// expected/total == 0. Аккумулятор открывается только с чанка 0 (защита
				// от массового удаления осколком стрима), поэтому единственное лечение —
				// перезапрос стрима с нуля. Окно 10 с покрывает и перестановку доставки:
				// опоздавший чанк 0 успевает открыть аккумулятор и снять метку раньше
				// таймера. Повтор каждые 10 с, а не один запрос: роутер хоста пускает
				// стрим с чанка 0 не чаще раза в 30 с (окно занято исходным запросом
				// этого стрима) и молча режет лишние — резюм должен дождаться открытого
				// окна (HostRequestThrottle: «клиентские ретраи придут позже»).
				World.Current.FleetFirstChunkMissAt = Time.unscaledTime;
				MpLog.Info("BuildingFleet stream stall: чанк 0 не пришёл — перезапрос стрима с нуля");
				ModEntry.Net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.BuildingResyncRequest,
					ChunkIndex = 0
				}));
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"TickFleetChunkStall: {ex.Message}");
		}
	}

	// Клиент: сверка построек с хостом. Короткая форма (без BuildingRefs) — только хеш: при
	// расхождении клиент просит полный список. Полная — ключи всех зданий хоста (возможно
	// чанками): лишнее локальное удаляется, недостающее запрашивается.
	internal static void OnFleet(NetMessage msg)
	{
		try
		{
			if (msg.BuildingRefs == null)
			{
				OnHostBeat(msg);
				return;
			}
			if (msg.ChunkCount > 1)
			{
				if (!AccumulateFleetChunk(msg))
				{
					return;
				}
			}
			else if (msg.WorldSeq > 0)
			{
				// Одночанковый список — тот же снимок, что многочанковый: граница свежести
				// обязана стать seq ЭТОГО снимка (как в AccumulateFleetChunk), а не оставаться
				// от прошлого сердцебиения/стрима. Устаревшая граница считала «свежими» здания,
				// которых в снимке уже нет, — снос пропускался (TouchedAfterFleetSnapshot),
				// и сверка повторяла цикл по новой.
				World.Current.FleetSnapshotWorldSeq = msg.WorldSeq;
			}
			var hostKeys = (msg.ChunkCount > 1 && World.Current.FleetChunkAccumulator != null)
				? World.Current.FleetChunkAccumulator
				: new HashSet<string>(msg.BuildingRefs);
			World.Current.FleetChunkAccumulator = null;
			World.Current.FleetExpectedChunk = 0;
			// Полный снимок сверен — отложенное «ждём чанк 0» неактуально: свежий снимок
			// мог прийти и одночанковым (мимо аккумулятора), метка осталась бы висеть
			// и крутила перезапросы стрима каждые 10 с (F4)
			World.Current.FleetFirstChunkMissAt = -999f;
			var pendingKeys = PendingCommands.PendingBuildKeys(msg.WorldSeq);
			var localBuildings = LazyManager<BuildingManager>.Current.GetAll();
			var toRemove = new List<Building>();
			var toRemoveKeys = new List<string>();
			var localKeys = new HashSet<string>();
			var cityKeys = WorldZones.TakeCityKeys(hostKeys);
			CollectBuildingsAbsentAtHost(localBuildings, hostKeys, cityKeys, pendingKeys, localKeys, toRemove, toRemoveKeys);
			ResolveOwnershipAfterFleet(localBuildings);
			if (toRemove.Count > 0 && !RemoveBuildingsAbsentAtHost(toRemove, toRemoveKeys, localKeys.Count, hostKeys.Count))
			{
				return;
			}
			RequestMissingHostBuildings(hostKeys, localKeys);
		}
		catch (Exception exFleet)
		{
			MpLog.Error($"WorldSyncClient.OnFleet failed: {exFleet.Message}");
		}
	}

	// Копит ключи многочанкового списка. true = пришёл последний чанк, можно сравнивать;
	// false = ждём следующий либо чанк отброшен (не по порядку / осколок старого стрима).
	private static bool AccumulateFleetChunk(NetMessage msg)
	{
		try
		{
			// Замыкающее от УСОХШЕГО флота (хост: WorldSyncHost.StreamFleet на резюм-чанк
			// за пределами нового флота) — единственный чанк с индексом >= ChunkCount.
			// Накопленное к нему — снимок T1 (чанки 0..k-1), а его собственный WorldSeq —
			// уже T2: сверка по устаревшему множеству оставляла бы снесенные у хоста между
			// T1 и T2 здания до зонной сверки, а граница свежести T2 поверх данных T1
			// переставала защищать построенное в этом окне (TouchedAfterFleetSnapshot).
			// Честный итог один — свежий снимок: аккумулятор сбрасываем, границу не трогаем
			// и перезапрашиваем стрим с нуля меткой World.Current.FleetFirstChunkMissAt (ветка F4
			// TickFleetChunkStall повторяет запрос каждые 10 с, пока у хоста не откроется
			// 30-с окно полного стрима).
			if (msg.ChunkIndex >= msg.ChunkCount)
			{
				MpLog.Info(
					$"BuildingFleet: замыкающее {msg.ChunkIndex}/{msg.ChunkCount} — флот усох, накопленный снимок устарел; перезапрос стрима с нуля");
				World.Current.FleetChunkAccumulator = null;
				World.Current.FleetExpectedChunk = 0;
				World.Current.FleetTotalChunks = 0;
				World.Current.FleetFirstChunkMissAt = Time.unscaledTime;
				return false;
			}
			if (msg.WorldSeq > 0)
			{
				World.Current.FleetSnapshotWorldSeq = msg.WorldSeq;
			}
			if (World.Current.FleetChunkAccumulator != null && msg.ChunkIndex != World.Current.FleetExpectedChunk)
			{
				MpLog.Dbg($"BuildingFleet: чанк {msg.ChunkIndex} != ожидаемый {World.Current.FleetExpectedChunk} — дроп (старый стрим)");
				return false;
			}
			if (World.Current.FleetChunkAccumulator == null)
			{
				// аккумулятор открывается ТОЛЬКО с чанка 0:
				// осколок перезапущенного стрима (чанк k>0) раньше открывал новый
				// набор — сравнение считало «отсутствующими» все здания чанков
				// 0..k-1 и МАССОВО удаляло их локально (ниже порога отказа)
				if (msg.ChunkIndex != 0)
				{
					MpLog.Dbg($"BuildingFleet: старт с чанка {msg.ChunkIndex} != 0 — дроп (осколок старого стрима)");
					// Дроп больше не молчалив для stall-детектора: чанк 0 этого стрима
					// потерян — отметить пропуск, TickFleetChunkStall перезапросит стрим
					// с нуля (F4). Каждый следующий фрагмент k>0 обновляет метку.
					World.Current.FleetFirstChunkMissAt = Time.unscaledTime;
					return false;
				}
				World.Current.FleetChunkAccumulator = new HashSet<string>();
				World.Current.FleetFirstChunkMissAt = -999f;
			}
			for (int i = 0; i < msg.BuildingRefs.Length; i++)
			{
				World.Current.FleetChunkAccumulator.Add(msg.BuildingRefs[i]);
			}
			MpLog.Dbg($"BuildingFleet chunk {msg.ChunkIndex}/{msg.ChunkCount} accumulated {World.Current.FleetChunkAccumulator.Count} refs");
			World.Current.FleetExpectedChunk = msg.ChunkIndex + 1;
			World.Current.FleetTotalChunks = msg.ChunkCount;
			World.Current.FleetLastChunkAt = Time.unscaledTime;
			if (msg.ChunkIndex + 1 < msg.ChunkCount)
			{
				return false;
			}
			MpLog.Info($"BuildingFleet: all {msg.ChunkCount} chunk(s) received, {World.Current.FleetChunkAccumulator.Count} total refs — comparing");
			return true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"BuildingFleet chunk accumulate failed: {ex.Message}");
			World.Current.FleetChunkAccumulator = null;
			World.Current.FleetExpectedChunk = 0;
			return false;
		}
	}

	// Заполняет localKeys ключами всех своих (не городских) построек и отбирает в toRemove те,
	// которых нет ни у хоста, ни среди собственных неподтверждённых команд.
	private static void CollectBuildingsAbsentAtHost(ImmutableList<Building> localBuildings, HashSet<string> hostKeys,
		HashSet<string> cityKeys, HashSet<string> pendingKeys, HashSet<string> localKeys, List<Building> toRemove, List<string> toRemoveKeys)
	{
		for (int i = 0; i < localBuildings.Count; i++)
		{
			var local = localBuildings[i];
			if (!WorldZones.IsTracked(local) || WorldZones.TakenByHostCity(local, cityKeys))
			{
				continue;
			}
			string localKey = WorldZones.StringKey(local);
			localKeys.Add(localKey);
			if (pendingKeys.Contains(localKey) || hostKeys.Contains(localKey))
			{
				continue;
			}
			if (local is Track && KnownWithOtherRotation(local, hostKeys, pendingKeys))
			{
				continue;
			}
			World.Current.BuildingRemovalAttempts.TryGetValue(localKey, out var removalAttempts);
			if (removalAttempts >= 3)
			{
				continue;
			}
			// свежее снимка флита: сущность подтверждена World-кадром новее границы —
			// не сносим (снимок устарел для этой сущности)
			if (TouchedAfterFleetSnapshot(localKey))
			{
				continue;
			}
			toRemove.Add(local);
			toRemoveKeys.Add(localKey);
		}
	}

	// Путь считается тем же, если хост знает его в той же клетке с любым поворотом.
	private static bool KnownWithOtherRotation(Building local, HashSet<string> hostKeys, HashSet<string> pendingKeys)
	{
		// префикс — StringKey без ротации (последней компоненты, вместе с разделителем):
		// формат ключа задан в одном месте, как у всей сверки
		string fullKey = WorldZones.StringKey(local);
		int lastComma = fullKey.LastIndexOf(',');
		string keyWithoutRotation = lastComma > 0 ? fullKey.Substring(0, lastComma + 1) : fullKey;
		for (int rotation = 0; rotation < 4; rotation++)
		{
			if (hostKeys.Contains(keyWithoutRotation + rotation) || pendingKeys.Contains(keyWithoutRotation + rotation))
			{
				return true;
			}
		}
		return false;
	}

	// фильтр свежести — здание подтверждено World-кадром новее
	// снимка флита -> снимок устарел для сущности, не трогаем
	private static bool TouchedAfterFleetSnapshot(string localKey)
	{
		if (!MpSettings.Data.SnapshotSeqFilter || World.Current.FleetSnapshotWorldSeq <= 0)
		{
			return false;
		}
		string touchKey = localKey;
		int lastComma = touchKey.LastIndexOf(',');
		if (lastComma > 0)
		{
			touchKey = touchKey.Substring(0, lastComma);
		}
		return ModEntry.LastTouchedByWorldSeq.TryGetValue(touchKey, out long touchedAt) && touchedAt > World.Current.FleetSnapshotWorldSeq;
	}

	// Разделение строго по одному зданию: компания не в реестре — Resolve (стартует/ведёт
	// 10-с окно AwaitingData с эскалацией в DataUnavailable), иначе — снять застрявшую
	// метку ожидания. Второй проход по ВСЕМ зданиям стирал метку, только что поставленную
	// первым, — окно ожидания сбрасывалось каждым флитом, и бейдж зависал в «ожидании» (F1).
	private static void ResolveOwnershipAfterFleet(ImmutableList<Building> localBuildings)
	{
		for (int i = 0; i < localBuildings.Count; i++)
		{
			var building = localBuildings[i];
			if (building == null || !building.IsBuilt)
			{
				continue;
			}
			if (building.Company != null && CompanyRegistry.ByGameId(building.Company.Id) == null)
			{
				OwnershipPolicy.Resolve(building, out var _);
			}
			else
			{
				OwnershipPolicy.ResolveAwaiting(building);
			}
		}
	}

	// false = сверку дальше не продолжаем: либо удалять пришлось бы слишком много (битая
	// синхронизация — список запрошен заново), либо удаление прошло не полностью.
	private static bool RemoveBuildingsAbsentAtHost(List<Building> toRemove, List<string> toRemoveKeys, int localCount, int hostCount)
	{
		int massDeleteThreshold = Math.Max(500, localCount / 4);
		if (toRemove.Count > massDeleteThreshold)
		{
			MpLog.Error(
				$"BuildingFleet: ОТКАЗ массового удаления — {toRemove.Count} из {localCount} отсутствуют у хоста (hostSet={hostCount}, "
					+ $"порог={massDeleteThreshold}). Битая синхронизация — запрашиваю ресинк заново");
			ModEntry.NotifyStatic(MpStrings.Get("mp_fleet_refused"));
			World.Current.FleetChunkAccumulator = null;
			World.Current.FleetExpectedChunk = 0;
			ModEntry.Net.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.BuildingResyncRequest,
				ChunkIndex = 0
			}));
			return false;
		}
		MpLog.Info(
			$"BuildingFleet: removing {toRemove.Count} local building(s) absent at host [{string.Join("; ", toRemoveKeys.ToArray())}]");
		var refs = new BuildingRefDto[toRemove.Count];
		for (int index = 0; index < toRemove.Count; index++)
		{
			refs[index] = BuildCapture.RefOf(toRemove[index]);
			World.Current.BuildingRemovalAttempts[toRemoveKeys[index]] =
				(World.Current.BuildingRemovalAttempts.TryGetValue(toRemoveKeys[index], out var attempts) ? attempts : 0) + 1;
		}
		if (!BuildCapture.ApplyObstacles(refs))
		{
			MpOpContext.RejectApply("obstacles_incomplete");
			return false;
		}
		// Успешный снос закрывает цикл «постройка→снос»: без сброса счётчика ключ,
		// трижды прошедший цикл за сессию, навсегда выпадал из сверки (CollectBuildingsAbsentAtHost
		// молча пропускает при >=3), и заново построенное по тому же ключу здание переставало сверяться
		foreach (string removedKey in toRemoveKeys)
		{
			World.Current.BuildingRemovalAttempts.Remove(removedKey);
		}
		return true;
	}

	// Здания хоста, которых нет локально (кроме невосстановимых ассетов): запрос их состояния,
	// не чаще раза в 10 с.
	private static void RequestMissingHostBuildings(HashSet<string> hostKeys, HashSet<string> localKeys)
	{
		int missingCount = 0;
		List<string> missing = null;
		foreach (string hostKey in hostKeys)
		{
			if (!localKeys.Contains(hostKey))
			{
				int separator = hostKey.IndexOf('@');
				if (separator <= 0
					|| !int.TryParse(hostKey.Substring(0, separator), out var hostId)
					|| !ModEntry._unrestorableAssets.Contains(hostId))
				{
					missingCount++;
					(missing ??= new List<string>()).Add(hostKey);
				}
			}
		}
		if (missingCount <= 0 || missing == null)
		{
			return;
		}
		if (Time.unscaledTime - World.Current.LastMissingBuildRequestAt > 10f)
		{
			World.Current.LastMissingBuildRequestAt = Time.unscaledTime;
			MpLog.Info($"BuildingFleet: {missingCount} host building(s) missing locally — requesting state DTOs");
			if (WorldRecovery.ClientApplyBroken)
			{
				ModEntry._resyncPendingRefs ??= new HashSet<string>();
				foreach (string missingKey in missing)
				{
					int rotationComma = missingKey.LastIndexOf(',');
					ModEntry._resyncPendingRefs.Add(rotationComma > 0 ? missingKey.Substring(0, rotationComma) : missingKey);
				}
			}
			ModEntry.Net.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.BuildingResyncRequest,
				BuildingRefs = missing.ToArray(),
				OperationId = ++ModEntry._resyncRequestSeq
			}));
		}
		else
		{
			MpLog.Dbg($"BuildingFleet: {missingCount} missing, request throttled (10s window)");
		}
	}
}
