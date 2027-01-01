using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

/// <summary>Сверка построек, сторона хоста. Раз в секунду (только при изменении) хост шлёт сердцебиение:
/// корень зон и число зданий. По запросу гостя отвечает вектором зон (~6 КБ), ключами отдельных зон,
/// полным списком построек или состоянием названных.</summary>
internal static class WorldSyncHost
{
	private const float BeatIntervalSeconds = 1f;

	private const float BeatKeepaliveSeconds = 15f;

	internal const int MaxZonesPerRequest = 16;

	private const int KeysPerMessage = 500;

	private sealed class State
	{
		public float LastWorldBeatAt;

		public float LastWorldBeatSentAt;

		public readonly Dictionary<int, WorldZones.Acc> HostZones = new();

		public long HostZoneRoot;

		public int HostZoneCount;

		public long ZonesWorldSeq = -1;

		public int ZonesBuildingCount = -1;

		public long ZonesEnds;

		public long BeatRoot;

		public int BeatCount = -1;

		public string BeatFingerprint;
	}

	private static readonly WorldSessionData<State> World = new();

	internal static void Reset()
	{
		World.Reset();
	}

	private static void RefreshZones(bool force)
	{
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		bool changed = force || World.Current.ZonesWorldSeq != OperationStreams.WorldSeq || World.Current.ZonesBuildingCount != buildings.Count;
		if (!changed)
		{
			return;
		}
		WorldZones.Scan(World.Current.HostZones, out ulong root, out int count);
		World.Current.HostZoneRoot = unchecked((long)root);
		World.Current.HostZoneCount = count;
		World.Current.ZonesWorldSeq = OperationStreams.WorldSeq;
		World.Current.ZonesBuildingCount = buildings.Count;
		World.Current.ZonesEnds = StateFingerprint.CountEnds();
	}

	private static NetMessage BuildBeat(string fingerprint)
	{
		return new NetMessage
		{
			Type = MsgType.BuildingFleet,
			WorldSeq = OperationStreams.WorldSeq,
			ZoneRoot = World.Current.HostZoneRoot,
			// ChunkIndex не заполняется: короткая форма (BuildingRefs == null) уходит в
			// WorldSyncClient.OnHostBeat раньше чанкового аккумулятора и читает только ZoneRoot/ChunkCount
			ChunkCount = World.Current.HostZoneCount,
			WorldInstanceId = MultiplayerState.WorldInstanceId,
			CaptureSeq = StaleGuard.NextOutgoing(),
			StateFingerprint = fingerprint
		};
	}

	internal static void Tick()
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience())
			{
				return;
			}
			float now = Time.unscaledTime;
			WorldSyncStats.LogSummaryIfDue(now, isHost: true);
			if (now - World.Current.LastWorldBeatAt < BeatIntervalSeconds)
			{
				return;
			}
			World.Current.LastWorldBeatAt = now;
			RefreshZones(force: false);
			string fingerprint = StateFingerprint.Serialize(StateFingerprint.ComputeWith(World.Current.ZonesEnds));
			bool changed = World.Current.HostZoneRoot != World.Current.BeatRoot || World.Current.HostZoneCount != World.Current.BeatCount || fingerprint != World.Current.BeatFingerprint;
			bool keepalive = now - World.Current.LastWorldBeatSentAt >= BeatKeepaliveSeconds;
			if (!changed && !keepalive)
			{
				return;
			}
			World.Current.BeatRoot = World.Current.HostZoneRoot;
			World.Current.BeatCount = World.Current.HostZoneCount;
			World.Current.BeatFingerprint = fingerprint;
			World.Current.LastWorldBeatSentAt = now;
			net.BroadcastLow(MpJson.Serialize(BuildBeat(fingerprint)));
			WorldSyncStats.Current.BeatsSent++;
			MpLog.Dbg($"WORLD-BEAT: root={World.Current.HostZoneRoot} count={World.Current.HostZoneCount} seq={OperationStreams.WorldSeq} state=[{fingerprint}]");
		}
		catch (Exception ex)
		{
			MpLog.Error($"WorldSyncHost.Tick failed: {ex.Message}");
		}
	}

	/// <summary>Хост: свежему клиенту сразу текущее сердцебиение (иначе в тихом мире он бы не
	/// знал корень хоста до следующего изменения).</summary>
	internal static void SendBeatTo(int peerKey)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost)
			{
				return;
			}
			RefreshZones(force: true);
			string fingerprint = StateFingerprint.Serialize(StateFingerprint.ComputeWith(World.Current.ZonesEnds));
			NetSession.SendToPeerKey(peerKey, MpJson.Serialize(BuildBeat(fingerprint)));
		}
		catch (Exception ex)
		{
			MpLog.Error($"WorldSyncHost.SendBeatTo failed: {ex.Message}");
		}
	}

	// MsgType.BuildingZonesRequest
	internal static void AnswerZonesRequest(NetMessage msg, int senderPeerKey)
	{
		if (!ModEntry.Net.IsHost)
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
			RefreshZones(force: true);
			if (vector)
			{
				var keys = new List<int>(World.Current.HostZones.Keys);
				keys.Sort();
				var sums = new long[keys.Count];
				var counts = new int[keys.Count];
				for (int i = 0; i < keys.Count; i++)
				{
					var acc = World.Current.HostZones[keys[i]];
					sums[i] = unchecked((long)acc.Sum);
					counts[i] = acc.Count;
				}
				NetSession.SendToPeerKey(senderPeerKey, MpJson.Serialize(new NetMessage
				{
					Type = MsgType.BuildingZones,
					ZoneMode = 0,
					WorldSeq = OperationStreams.WorldSeq,
					ZoneRoot = World.Current.HostZoneRoot,
					ChunkCount = World.Current.HostZoneCount,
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
			StreamZoneItems(senderPeerKey, null, wanted, WorldZones.KeysInZones(wanted), OperationStreams.WorldSeq);
		}
		catch (Exception ex)
		{
			MpLog.Error($"WorldSyncHost.AnswerZonesRequest failed: {ex.Message}");
		}
	}

	/// <summary>Содержимое участков пачками: ключи построек (kind == null) или предметы LinkKind.</summary>
	internal static void StreamZoneItems(int senderPeerKey, string kind, HashSet<int> zones, List<string> allKeys, long seq)
	{
		int total = Math.Max(1, (allKeys.Count + KeysPerMessage - 1) / KeysPerMessage);
		var zoneList = new List<int>(zones).ToArray();
		// Сериализация и отправка — фоновым потоком с паузами, как флит-стрим
		// (StreamFleet): потолок батча — 16 зон × 500 ключей ≈ 33 JSON по
		// ~10 КБ одним кадром, слишком большой всплеск для главного потока. Ключи и seq
		// снимка собираются здесь (проход по миру — только главный поток); порядок и
		// содержимое сообщений не меняются — клиентский аккумулятор (WorldSyncClient.OnZoneKeys) собирает
		// чанки независимо от пауз.
		var net = ModEntry.Net;
		var streamThread = new Thread(() =>
		{
			try
			{
				var addressee = HostPeerRegistry.Find(senderPeerKey);
				if (addressee == null)
				{
					return;
				}
				lock (addressee.ZoneAnswerGate)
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
							StateHealGroups = kind,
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
				}
				MpLog.Info($"WORLD-SYNC: sent {allKeys.Count} {kind ?? "building"} key(s) of {zones.Count} zone(s) to peer {senderPeerKey}");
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

	private static List<List<string>> CollectFleetChunks(out int totalChunks)
	{
		var chunks = new List<List<string>>();
		List<string> chunk = null;
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		int index = 0;
		for (int i = 0; i < buildings.Count; i++)
		{
			var building = buildings[i];
			string key = WorldZones.IsTracked(building) ? WorldZones.StringKey(building)
				: building != null ? WorldZones.CityKey(building) : null;
			if (key != null)
			{
				int chunkIndex = index / 200;
				if (chunk == null || chunkIndex >= chunks.Count)
				{
					chunk = new List<string>(210);
					chunks.Add(chunk);
				}
				chunk.Add(key);
				index++;
			}
		}
		totalChunks = chunks.Count;
		return chunks;
	}

	internal static void StreamFleet(int requestingPeerKey, int chunkIndex)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost)
			{
				return;
			}
			// Граница ДО сбора: чанки собираются не мгновенно, и граница, взятая после,
			// молча включала бы операции, случившиеся во время сбора (при выносе сбора
			// из главного потока снимок их уже не отражает — а фильтр свежести их пропустит)
			long snapshotWorldSeq = OperationStreams.WorldSeq;
			var chunks = CollectFleetChunks(out var totalChunks);
			if (chunkIndex < 0)
			{
				chunkIndex = 0;
			}
			if (chunkIndex >= totalChunks)
			{
				// Флот УСЫХАЛ (снос построек уменьшил число чанков): резюм-запрос на чанке k,
				// которого больше нет, раньше молча завершался — клиент навсегда оставался
				// с открытым аккумулятором (резюм-запросы каждые 10 с вхолостую, чанки нового
				// стрима с индексами < k отбрасываются). Одночанковый/пустой флот шлём как есть
				// (клиент при ChunkCount=1 сравнивает напрямую, игнорируя аккумулятор);
				// многочанковый закрываем пустым чанком с запрошенным индексом (индекс
				// совпадает с ожидаемым, k >= ChunkCount): накопленное клиентом — снимок T1,
				// сверять по нему нельзя (снос между снимками невидим, граница свежести
				// T2 не соответствует данным) — клиент сбрасывает аккумулятор и перезапрашивает
				// стрим с нуля (WorldSyncClient.AccumulateFleetChunk распознаёт замыкающее по индексу
				// за пределами ChunkCount).
				bool singleChunkFleet = totalChunks <= 1;
				// Без CaptureSeq: замыкающее — часть полного стрима, порядок задаёт
				// ChunkIndex (не seq). Общий с heartbeat'ами счётчик здесь конкурировал
				// с ними: парковка этого сообщения в replay пропускала heartbeat с бОльшим
				// seq вперёд, и замыкающее отбрасывалось клиентом как опоздавшее (stall).
				NetSession.SendToPeerKey(requestingPeerKey, MpJson.Serialize(new NetMessage
				{
					Type = MsgType.BuildingFleet,
					BuildingRefs = totalChunks == 1 ? chunks[0].ToArray() : Array.Empty<string>(),
					ChunkIndex = singleChunkFleet ? 0 : chunkIndex,
					ChunkCount = singleChunkFleet ? 1 : totalChunks,
					SaveCompressed = false,
					WorldSeq = snapshotWorldSeq, // фильтр свежести
					WorldInstanceId = MultiplayerState.WorldInstanceId
				}));
				MpLog.Info(
					$"BuildingFleet stream: чанк {chunkIndex} за пределами флота из {totalChunks} чанк(ов) — замыкающее сообщение peer {requestingPeerKey}");
				return;
			}
			var streamThread = new Thread(() =>
			{
				try
				{
					int sent = 0;
					for (int i = chunkIndex; i < totalChunks; i++)
					{
						var peer = HostPeerRegistry.Find(requestingPeerKey);
						if (peer == null)
						{
							MpLog.Info($"BuildingFleet stream: peer {requestingPeerKey} ушёл — прерываем на чанке {i}");
							return;
						}
						var chunk = chunks[i];
						if (chunk != null && chunk.Count != 0)
						{
							// Чанки — БЕЗ CaptureSeq: StaleGuard сравнивает seq с heartbeat'ами
							// того же типа BuildingFleet, а seq из общего счётчика назначается здесь
							// (фоновый поток) ДО постановки в очередь — heartbeat из главного потока
							// успевал получить бОльший seq и доехать раньше (Sleep-пейсинг стрима,
							// replay-парковка у недоготовых пиров), и чанк отбрасывался как
							// опоздавший: потеря чанка 0 молча убивала стрим, середины — 10-с stall.
							// Порядок стрима обеспечивает сам себя: ChunkIndex + аккумулятор клиента.
							string json = MpJson.Serialize(new NetMessage
							{
								Type = MsgType.BuildingFleet,
								BuildingRefs = chunk.ToArray(),
								ChunkIndex = i,
								ChunkCount = totalChunks,
								SaveCompressed = false,
								WorldSeq = snapshotWorldSeq, // фильтр свежести
								WorldInstanceId = MultiplayerState.WorldInstanceId
							});
							// Флот-чанк — НЕ подтверждение операции: через общий SendToPeerKey он
							// попадал в транзакционный op-буфер, и неудачная операция хоста
							// выбрасывала его вместе со своими кадрами — потерянный чанк клиент
							// ловил только 10-с stall-резюмом. Готовому пиру (replay пуст) шлём
							// напрямую мимо буфера; недоготовому — как раньше, в replay-очередь.
							if (peer.Phase == HostPeerPhase.Ready && peer.Replay.IsEmpty)
							{
								net.SendToPeer(requestingPeerKey, json);
							}
							else
							{
								NetSession.SendToPeerKey(requestingPeerKey, json);
							}
							sent++;
							Thread.Sleep(5);
						}
					}
					MpLog.Info($"BuildingFleet stream: {sent} чанков ({totalChunks} всего) отправлено peer {requestingPeerKey}");
				}
				catch (Exception exStream)
				{
					MpLog.Error($"BuildingFleet stream failed: {exStream.Message}");
				}
			})
			{
				IsBackground = true,
				Name = "VTMP-FleetStream"
			};
			streamThread.Start();
		}
		catch (Exception ex)
		{
			MpLog.Error($"WorldSyncHost.StreamFleet failed: {ex.Message}");
		}
	}

	internal static void AnswerResync(NetMessage msg, int requesterPeerKey)
	{
		try
		{
			if (string.Equals(msg.Reason, FreeEndHeal.Tag, StringComparison.Ordinal))
			{
				FreeEndHeal.Answer(msg, requesterPeerKey);
				return;
			}
			if (msg.BuildingRefs != null && msg.BuildingRefs.Length != 0 && requesterPeerKey != 0)
			{
				// Адресный батч — тяжёлый (полный проход мира + сборка DTO на каждый ключ):
				// без частотного лимита один запрос стоил до 4096 полных сканов зданий на
				// главном потоке. Легитимный клиент шлёт их окнами по 10 с — чаще только
				// сломанный/злонамеренный.
				if (!HostRequestThrottle.Allow(requesterPeerKey, HostRequestThrottle.BuildingResyncBatch, 1f))
				{
					return;
				}
				// один проход по миру вместо полного скана НА каждый ключ (было 4096×O(N));
				// ключ — WorldZones.StringKey: единый формат с флит-чанками и клиентской сверкой
				var buildingsByKey = new Dictionary<string, Building>();
				var allBuildings = LazyManager<BuildingManager>.Current.GetAll();
				for (int buildingIndex = 0; buildingIndex < allBuildings.Count; buildingIndex++)
				{
					var trackedBuilding = allBuildings[buildingIndex];
					if (trackedBuilding != null && WorldZones.IsTracked(trackedBuilding))
					{
						buildingsByKey[WorldZones.StringKey(trackedBuilding)] = trackedBuilding;
					}
				}
				int sent = 0;
				for (int i = 0; i < msg.BuildingRefs.Length; i++)
				{
					if (!buildingsByKey.TryGetValue(msg.BuildingRefs[i], out var building))
					{
						continue;
					}
					try
					{
						// мосты/туннели: общий путь (BuildConfirmed) не вызывал SetType — тип и
						// высота моста терялись при ресинке. Шлём их тем же каналом, что и стройка
						var bridgeDto = TrackBuildSync.BridgeDtoOf(building, out var bridgeKind);
						if (bridgeDto != null)
						{
							NetSession.SendToPeerKey(requesterPeerKey, MpJson.Serialize(new NetMessage
							{
								Type = MsgType.TrackBuildConfirmed,
								TrackKind = bridgeKind,
								Bridges = new BridgeSegmentDto[] { bridgeDto },
								CompanyId = (byte)(building.Company != null ? building.Company.Id : 0)
							}));
							sent++;
							continue;
						}
						// путь — сегментом (как при постройке), остальное — общим BuildConfirmed
						var track = building as Track;
						var segment = track != null ? TrackSync.SegmentDtoOf(track) : null;
						if (segment != null)
						{
							NetSession.SendToPeerKey(requesterPeerKey, MpJson.Serialize(new NetMessage
							{
								Type = MsgType.TrackBuildConfirmed,
								TrackKind = segment.TrackKindForRebuild,
								TrackSegments = new TrackSegmentDto[] { segment },
								CompanyId = (byte)(building.Company != null ? building.Company.Id : 0)
							}));
						}
						else
						{
							var message = new NetMessage
							{
								Type = MsgType.BuildConfirmed,
								AssetId = building.AssetId,
								X = building.Position.X,
								Y = building.Position.Y,
								Z = building.Position.Z,
								Rotation = (int)building.Rotation,
								CompanyId = (byte)(building.Company != null ? building.Company.Id : 0),
								Extra = BuildingExtraSync.Capture(building)
							};
							NetSession.SendToPeerKey(requesterPeerKey, MpJson.Serialize(message));
						}
						sent++;
					}
					catch (Exception ex)
					{
						MpLog.Error($"BuildingResync state capture failed for '{msg.BuildingRefs[i]}': {ex.Message}");
					}
				}
				MpLog.Info($"BuildingResync: sent {sent}/{msg.BuildingRefs.Length} building state DTOs to peer {requesterPeerKey}");
				// Полный стрим отсюда недостижим и не должен возвращаться: роутер
				// (HandleCase_BuildingResyncRequest) пускает сюда только непустые refs,
				// а полный стрим — это пустые/отсутствующие refs, и только через роутер —
				// ожившая ветка обходила бы троттлинг роутера (30 с на полный стрим).
			}
		}
		catch (Exception exResync)
		{
			MpLog.Error($"WorldSyncHost.AnswerResync failed: {exResync.Message}");
		}
	}
}
