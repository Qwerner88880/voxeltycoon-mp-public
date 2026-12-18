using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Полный ресинк строений: флит-чанки, реестр ключей, запросы недостающего, приём флита клиентом.
public partial class ModEntry
{
	// seq последнего снимка флита — граница свежести фильтра FRESHNESS (TouchedAfterFleetSnapshot)
	private static long _fleetSnapshotWorldSeq;

	private static float _nextResyncBatchFlushAt;

	// Темп отправки адресных батчей согласован с хостовым троттлом: HandleBuildingResync
	// пропускает их через HostRequestThrottle.Allow(peer, BuildingResyncBatch, 1f) и молча
	// отбрасывает непрошедшие окно, а ключи после отправки удаляются без подтверждения —
	// батч мимо троттла терялся до повторного отказа-источника (defer-таймаут, аудит путей).
	// Запас сверх окна 1 с — на джиттер доставки и конкуренцию за то же окно kind 6 с FreeEndHeal.
	private const float ResyncBatchSendMinIntervalSeconds = 2f;

	private static float _lastResyncBatchSentAt = -999f;

	// Кулдаун повтора адресного запроса одного ключа после отправки: до конца окна ключ
	// остаётся в _resyncKeyNextAt, и повторные срабатывания источников отказа в окне
	// игнорируются — иначе один и тот же ключ уходил хосту каждым батчем (F3)
	private const float ResyncKeyCooldownSeconds = 10f;

	// Значение _resyncKeyNextAt для ключа, который ждёт отправки; неотрицательные
	// значения — «не раньше чем» после успешной отправки
	private const float ResyncKeyPending = -1f;

	private static float _lastMissingBuildRequestAt = -10f;

	// Момент последнего чанка k>0, пришедшего при закрытом аккумуляторе: потеряно начало
	// стрима (чанк 0) либо это хвост старого стрима. Кормит вторую ветку TickFleetChunkStall:
	// без метки потеря ПЕРВОГО чанка не детектировалась вовсе — expected/total оставались 0,
	// аккумулятор null, резюм не уходил, сверка ждала зонного фолбэка с минутным бэкоффом (F4).
	// -999 — пропуска начала не зафиксировано.
	private static float _fleetFirstChunkMissAt = -999f;

	private static void TickFleetChunkStall()
	{
		try
		{
			if (_fleetChunkAccumulator != null
				&& _fleetExpectedChunk > 0
				&& _fleetExpectedChunk < _fleetTotalChunks
				&& Time.unscaledTime - _fleetLastChunkAt >= 10f)
			{
				_fleetLastChunkAt = Time.unscaledTime;
				MpLog.Info($"BuildingFleet stream stall на чанке {_fleetExpectedChunk}/{_fleetTotalChunks} — резюм");
				Net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.BuildingResyncRequest,
					ChunkIndex = _fleetExpectedChunk
				}));
			}
			else if (_fleetFirstChunkMissAt > 0f
				&& Time.unscaledTime - _fleetFirstChunkMissAt >= 10f)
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
				_fleetFirstChunkMissAt = Time.unscaledTime;
				MpLog.Info("BuildingFleet stream stall: чанк 0 не пришёл — перезапрос стрима с нуля");
				Net.SendToHost(MpJson.Serialize(new NetMessage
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

	internal static void MissingRefsOf(TrackRefDto[] opRefs, TrackSegmentDto[] embedded, out BuildingRefDto[] refs,
		out DependencyRegistry.DepKind[] kinds, out int[] connections)
	{
		List<BuildingRefDto> missingRefs = null;
		List<int> missingConnections = null;
		if (opRefs == null)
		{
			refs = null;
			kinds = null;
			connections = null;
			return;
		}
		foreach (var opRef in opRefs)
		{
			if (opRef == null)
			{
				continue;
			}
			bool embeddedInPayload = false;
			int index = 0;
			// Ротация — часть идентичности сегмента (формат ключа «AssetId@X,Y,Z,Rotation» и
			// BuildCapture.FindByRef её различает): сегмент той же клетки с другим поворотом —
			// другой путь, он не закрывает зависимость этого connection (F13)
			while (embedded != null && index < embedded.Length)
			{
				var segment = embedded[index];
				if (segment != null
					&& segment.AssetId == opRef.AssetId
					&& segment.X == opRef.X
					&& segment.Y == opRef.Y
					&& segment.Z == opRef.Z
					&& segment.Rotation == opRef.Rotation)
				{
					embeddedInPayload = true;
					break;
				}
				index++;
			}
			if (!embeddedInPayload)
			{
				missingRefs ??= new List<BuildingRefDto>();
				missingConnections ??= new List<int>();
				missingRefs.Add(new BuildingRefDto
				{
					AssetId = opRef.AssetId,
					X = opRef.X,
					Y = opRef.Y,
					Z = opRef.Z,
					Rotation = opRef.Rotation
				});
				missingConnections.Add(opRef.ConnectionIndex);
			}
		}
		refs = (missingRefs != null && missingRefs.Count > 0) ? missingRefs.ToArray() : null;
		if (refs != null)
		{
			kinds = new DependencyRegistry.DepKind[refs.Length];
			for (int i = 0; i < kinds.Length; i++)
			{
				kinds[i] = DependencyRegistry.DepKind.TrackConnection;
			}
			connections = missingConnections.ToArray();
		}
		else
		{
			kinds = null;
			connections = null;
		}
	}

	internal static void RequestBuildingResync(BuildingRefDto target, string reason)
	{
		if (target == null)
		{
			return;
		}
		float now = Time.unscaledTime;
		string key = $"{target.AssetId}@{target.X},{target.Y},{target.Z},{target.Rotation}";
		// Значение _resyncKeyNextAt: ResyncKeyPending — ключ ждёт отправки, иначе — время,
		// раньше которого ключ перезапрашивать нельзя (кулдаун после отправки). Раньше ключ
		// удалялся сразу после отправки, и повторный вызов здесь вставал в очередь снова —
		// «10-секундный cooldown» не троттлил повторы одного ключа (F3)
		if (!_resyncKeyNextAt.TryGetValue(key, out var nextAt) || now >= nextAt)
		{
			_resyncKeyNextAt[key] = ResyncKeyPending;
			if (_resyncKeyNextAt.Count > 256)
			{
				_resyncKeyNextAt.Clear();
				_resyncKeyNextAt[key] = ResyncKeyPending;
			}
			MpLog.Info($"Resync dependency queued — {reason} [{key}] pending={_resyncKeyNextAt.Count}");
		}
	}

	private static void FlushPendingResyncRequests()
	{
		if (_resyncKeyNextAt.Count == 0)
		{
			return;
		}
		float now = Time.unscaledTime;
		// Темп отправки обязателен и для полного батча: гейт ниже раньше пропускал ≥16 ключей
		// мимо окна накопления каждый кадр — хост отбрасывал все батчи, кроме первого
		// в своём окне 1 с, и ключи терялись уже удалёнными
		if (now - _lastResyncBatchSentAt < ResyncBatchSendMinIntervalSeconds)
		{
			return;
		}
		if (now < _nextResyncBatchFlushAt && _resyncKeyNextAt.Count < ResyncBatchMaxKeys)
		{
			return;
		}
		_nextResyncBatchFlushAt = now + ResyncBatchFlushSeconds;
		var batch = new List<string>(Math.Min(ResyncBatchMaxKeys, _resyncKeyNextAt.Count));
		List<string> expired = null;
		foreach (var pair in _resyncKeyNextAt)
		{
			if (pair.Value > now)
			{
				// кулдаун после отправки ещё действует — пропустить, не удаляя
				continue;
			}
			if (pair.Value >= 0f)
			{
				// кулдаун истёк и ни один источник не перезапросил ключ — забываем запись
				expired ??= new List<string>();
				expired.Add(pair.Key);
				continue;
			}
			// ResyncKeyPending: ещё не отправлено — уходит в батч независимо от того,
			// сколько ждало (раньше «просроченные» записи выбрасывались без отправки — F3)
			batch.Add(pair.Key);
			if (batch.Count < ResyncBatchMaxKeys)
			{
				continue;
			}
			break;
		}
		if (expired != null)
		{
			foreach (string expiredKey in expired)
			{
				_resyncKeyNextAt.Remove(expiredKey);
			}
		}
		if (batch.Count == 0)
		{
			return;
		}
		MpLog.Info($"Requesting TARGETED building resync — batch of {batch.Count} deps");
		try
		{
			Net?.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.BuildingResyncRequest,
				BuildingRefs = batch.ToArray()
			}));
		}
		catch (Exception ex)
		{
			MpLog.Error($"FlushPendingResyncRequests failed: {ex.Message}");
			return;
		}
		_lastResyncBatchSentAt = now;
		// Отправленный ключ не удаляется, а уходит в кулдаун: повторные вызовы
		// RequestBuildingResync до конца окна игнорируются, и один ключ не может
		// уйти хосту чаще раза в 10 с (F3)
		foreach (string sentKey in batch)
		{
			_resyncKeyNextAt[sentKey] = now + ResyncKeyCooldownSeconds;
		}
	}

	private static List<List<string>> CollectAllBuildingFleetChunks(out int totalChunks)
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

	private static void StreamBuildingFleetChunks(int requestingPeerKey, int chunkIndex)
	{
		try
		{
			var net = Net;
			if (net == null || !net.IsActive || !net.IsHost)
			{
				return;
			}
			// Граница ДО сбора: чанки собираются не мгновенно, и граница, взятая после,
			// молча включала бы операции, случившиеся во время сбора (при выносе сбора
			// из главного потока снимок их уже не отражает — а фильтр свежести их пропустит)
			long snapshotWorldSeq = OperationStreams.WorldSeq;
			var chunks = CollectAllBuildingFleetChunks(out var totalChunks);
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
				// стрим с нуля (AccumulateFleetChunk распознаёт замыкающее по индексу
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
			MpLog.Error($"StreamBuildingFleetChunks failed: {ex.Message}");
		}
	}

	// Клиент: сверка построек с хостом. Короткая форма (без BuildingRefs) — только хеш: при
	// расхождении клиент просит полный список. Полная — ключи всех зданий хоста (возможно
	// чанками): лишнее локальное удаляется, недостающее запрашивается.
	private void HandleBuildingFleet(NetMessage msg)
	{
		try
		{
			if (msg.BuildingRefs == null)
			{
				OnHostWorldBeat(msg);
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
				_fleetSnapshotWorldSeq = msg.WorldSeq;
			}
			var hostKeys = (msg.ChunkCount > 1 && _fleetChunkAccumulator != null)
				? _fleetChunkAccumulator
				: new HashSet<string>(msg.BuildingRefs);
			_fleetChunkAccumulator = null;
			_fleetExpectedChunk = 0;
			// Полный снимок сверен — отложенное «ждём чанк 0» неактуально: свежий снимок
			// мог прийти и одночанковым (мимо аккумулятора), метка осталась бы висеть
			// и крутила перезапросы стрима каждые 10 с (F4)
			_fleetFirstChunkMissAt = -999f;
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
			MpLog.Error($"HandleBuildingFleet failed: {exFleet.Message}");
		}
	}

	private static readonly System.Collections.Generic.Dictionary<string, float> _stateHealAskedAt = new();

	private static readonly System.Collections.Generic.Dictionary<string, float> _stateMismatchSince = new();

	// Данные мода (лицензии, места, контракты, авторство) — копия хостовых: расхождение лечится
	// повторной рассылкой. Не чаще раза в 30 с на группу; пути и здания так не лечим.
	// localFingerprint — локальный отпечаток из CompareStateFingerprint: Compute() обходит все
	// здания, второй раз на ту же сверку его не считаем.
	private static void RequestStateHeal(string hostFingerprint, Dictionary<string, long> localFingerprint)
	{
		var net = Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			return;
		}
		var wanted = new System.Collections.Generic.List<string>();
		float now = Time.unscaledTime;
		var diffKeys = StateFingerprint.DiffKeys(hostFingerprint, localFingerprint);
		// сошедшиеся группы забываем: отсчёт «давно расходится» идёт заново
		foreach (string known in new System.Collections.Generic.List<string>(_stateMismatchSince.Keys))
		{
			if (!diffKeys.Contains(known))
			{
				_stateMismatchSince.Remove(known);
			}
		}
		foreach (string key in diffKeys)
		{
			bool healable = key == "lic" || key == "dep" || key == "ctr" || key == "aut";
			if (!_stateMismatchSince.ContainsKey(key))
			{
				_stateMismatchSince[key] = now;
			}
			// расхождение моложе 8 с — скорее всего дельта ещё в пути, полный пересыл не нужен
			bool persistent = now - _stateMismatchSince[key] >= 8f;
			if (healable && persistent && (!_stateHealAskedAt.TryGetValue(key, out float askedAt) || now - askedAt >= 30f))
			{
				_stateHealAskedAt[key] = now;
				wanted.Add(key);
			}
		}
		// «ends» не лечится пересылкой данных: свободные концы проверяем у хоста по конкретным кускам
		if (diffKeys.Contains("ends") && _stateMismatchSince.TryGetValue("ends", out float endsSince) && now - endsSince >= 8f)
		{
			FreeEndHeal.RequestIfDue(net);
		}
		if (wanted.Count == 0)
		{
			return;
		}
		MpLog.Info($"STATE-HEAL: asking host to resend [{string.Join(",", wanted)}]");
		net.SendToHost(MpJson.Serialize(new NetMessage
		{
			Type = MsgType.StateHealRequest,
			StateHealGroups = string.Join(",", wanted)
		}));
	}

	// Клиент: сверка отпечатков состояния мода с хостом. Только отчёт в лог (что именно
	// разошлось), ресинк зданий остаётся за хешем зданий; повтор одной и той же картины
	// в лог не пишется.
	private static string _lastStateDiffText;

	/// <summary>Последний итог сверки состояния мода с хостом: null — сверки ещё не было, пусто — совпало.</summary>
	internal static string LastStateCheckText => _lastStateDiffText;

	private static void CompareStateFingerprint(NetMessage msg)
	{
		try
		{
			if (string.IsNullOrEmpty(msg.StateFingerprint))
			{
				return;
			}
			// один Compute() на сверку: отпечаток нужен и логу (Diff), и лечению (RequestStateHeal)
			var local = StateFingerprint.Compute();
			var diffs = StateFingerprint.Diff(msg.StateFingerprint, local);
			string text = string.Join("; ", diffs);
			RequestStateHeal(msg.StateFingerprint, local);
			if (text == _lastStateDiffText)
			{
				return;
			}
			_lastStateDiffText = text;
			if (diffs.Count > 0)
			{
				// одно только авторство — обычное отставание дельты (она идёт отдельным сообщением),
				// не ошибка; при затянувшемся расхождении его вылечит STATE-HEAL
				bool onlyAuthorship = diffs.Count == 1 && diffs[0].StartsWith("aut:", StringComparison.Ordinal);
				if (onlyAuthorship)
				{
					MpLog.Info($"STATE-CHECK catching up with host: {text}");
				}
				else
				{
					MpLog.Error($"STATE-CHECK mismatch with host: {text}");
				}
				if (text.Contains("ends:"))
				{
					MpLog.Info($"STATE-CHECK free path ends here: {StateFingerprint.DescribeFreeEnds(12)}");
				}
			}
			else
			{
				MpLog.Info("STATE-CHECK ok: licenses/deposit slots/contracts/authorship/joints match the host");
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModEntry.CompareStateFingerprint", swallowed);
		}
	}

	// Копит ключи многочанкового списка. true = пришёл последний чанк, можно сравнивать;
	// false = ждём следующий либо чанк отброшен (не по порядку / осколок старого стрима).
	private bool AccumulateFleetChunk(NetMessage msg)
	{
		try
		{
			// Замыкающее от УСОХШЕГО флота (хост: StreamBuildingFleetChunks на резюм-чанк
			// за пределами нового флота) — единственный чанк с индексом >= ChunkCount.
			// Накопленное к нему — снимок T1 (чанки 0..k-1), а его собственный WorldSeq —
			// уже T2: сверка по устаревшему множеству оставляла бы снесенные у хоста между
			// T1 и T2 здания до зонной сверки, а граница свежести T2 поверх данных T1
			// переставала защищать построенное в этом окне (TouchedAfterFleetSnapshot).
			// Честный итог один — свежий снимок: аккумулятор сбрасываем, границу не трогаем
			// и перезапрашиваем стрим с нуля меткой _fleetFirstChunkMissAt (ветка F4
			// TickFleetChunkStall повторяет запрос каждые 10 с, пока у хоста не откроется
			// 30-с окно полного стрима).
			if (msg.ChunkIndex >= msg.ChunkCount)
			{
				MpLog.Info(
					$"BuildingFleet: замыкающее {msg.ChunkIndex}/{msg.ChunkCount} — флот усох, накопленный снимок устарел; перезапрос стрима с нуля");
				_fleetChunkAccumulator = null;
				_fleetExpectedChunk = 0;
				_fleetTotalChunks = 0;
				_fleetFirstChunkMissAt = Time.unscaledTime;
				return false;
			}
			if (msg.WorldSeq > 0)
			{
				_fleetSnapshotWorldSeq = msg.WorldSeq;
			}
			if (_fleetChunkAccumulator != null && msg.ChunkIndex != _fleetExpectedChunk)
			{
				MpLog.Dbg($"BuildingFleet: чанк {msg.ChunkIndex} != ожидаемый {_fleetExpectedChunk} — дроп (старый стрим)");
				return false;
			}
			if (_fleetChunkAccumulator == null)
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
					_fleetFirstChunkMissAt = Time.unscaledTime;
					return false;
				}
				_fleetChunkAccumulator = new HashSet<string>();
				_fleetFirstChunkMissAt = -999f;
			}
			for (int i = 0; i < msg.BuildingRefs.Length; i++)
			{
				_fleetChunkAccumulator.Add(msg.BuildingRefs[i]);
			}
			MpLog.Dbg($"BuildingFleet chunk {msg.ChunkIndex}/{msg.ChunkCount} accumulated {_fleetChunkAccumulator.Count} refs");
			_fleetExpectedChunk = msg.ChunkIndex + 1;
			_fleetTotalChunks = msg.ChunkCount;
			_fleetLastChunkAt = Time.unscaledTime;
			if (msg.ChunkIndex + 1 < msg.ChunkCount)
			{
				return false;
			}
			MpLog.Info($"BuildingFleet: all {msg.ChunkCount} chunk(s) received, {_fleetChunkAccumulator.Count} total refs — comparing");
			return true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"BuildingFleet chunk accumulate failed: {ex.Message}");
			_fleetChunkAccumulator = null;
			_fleetExpectedChunk = 0;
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
			_buildingRemovalAttempts.TryGetValue(localKey, out var removalAttempts);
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
		if (!MpSettings.Data.SnapshotSeqFilter || _fleetSnapshotWorldSeq <= 0)
		{
			return false;
		}
		string touchKey = localKey;
		int lastComma = touchKey.LastIndexOf(',');
		if (lastComma > 0)
		{
			touchKey = touchKey.Substring(0, lastComma);
		}
		return LastTouchedByWorldSeq.TryGetValue(touchKey, out long touchedAt) && touchedAt > _fleetSnapshotWorldSeq;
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
			NotifyStatic(MpStrings.Get("mp_fleet_refused"));
			_fleetChunkAccumulator = null;
			_fleetExpectedChunk = 0;
			Net.SendToHost(MpJson.Serialize(new NetMessage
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
			_buildingRemovalAttempts[toRemoveKeys[index]] =
				(_buildingRemovalAttempts.TryGetValue(toRemoveKeys[index], out var attempts) ? attempts : 0) + 1;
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
			_buildingRemovalAttempts.Remove(removedKey);
		}
		return true;
	}

	// Здания хоста, которых нет локально (кроме невосстановимых ассетов): запрос их состояния,
	// не чаще раза в 10 с.
	private void RequestMissingHostBuildings(HashSet<string> hostKeys, HashSet<string> localKeys)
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
					|| !_unrestorableAssets.Contains(hostId))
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
		if (Time.unscaledTime - _lastMissingBuildRequestAt > 10f)
		{
			_lastMissingBuildRequestAt = Time.unscaledTime;
			MpLog.Info($"BuildingFleet: {missingCount} host building(s) missing locally — requesting state DTOs");
			if (WorldRecovery.ClientApplyBroken)
			{
				_resyncPendingRefs ??= new HashSet<string>();
				foreach (string missingKey in missing)
				{
					int rotationComma = missingKey.LastIndexOf(',');
					_resyncPendingRefs.Add(rotationComma > 0 ? missingKey.Substring(0, rotationComma) : missingKey);
				}
			}
			Net.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.BuildingResyncRequest,
				BuildingRefs = missing.ToArray(),
				OperationId = ++_resyncRequestSeq
			}));
		}
		else
		{
			MpLog.Dbg($"BuildingFleet: {missingCount} missing, request throttled (10s window)");
		}
	}

	private static void HandleBuildingResync(NetMessage msg, int requesterPeerKey)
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
			MpLog.Error($"HandleBuildingResync failed: {exResync.Message}");
		}
	}

	internal static void ResetFleetResyncState()
	{
		try
		{
			ResetWorldSyncState();
			_fleetChunkAccumulator = null;
			_fleetExpectedChunk = 0;
			_fleetTotalChunks = 0;
			_fleetLastChunkAt = -999f;
			_fleetFirstChunkMissAt = -999f;
			// Граница свежести снимка, STATE-HEAL-окна (8 с/30 с), троттл запросов
			// недостающих и дедуп лога сверки — состояние сессии: значения прошлого
			// мира/хоста переживали сброс и протекали в следующую сессию — окна
			// гасили лечение первого расхождения нового мира, дедуп — его лог (F2)
			_fleetSnapshotWorldSeq = 0;
			_lastMissingBuildRequestAt = -10f;
			_stateHealAskedAt.Clear();
			_stateMismatchSince.Clear();
			_lastStateDiffText = null;
			_resyncKeyNextAt.Clear();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ResetFleetResyncState failed: {ex.Message}");
		}
	}

	private void AppendPlayerAttempts(NetMessage roster)
	{
		var attempts = _cursorSync.ConfirmedAttemptsSnapshot();
		int[] playerIds = roster.PlayerIds;
		roster.PlayerAttempts = new string[playerIds?.Length ?? 0];
		for (int i = 0; i < roster.PlayerAttempts.Length; i++)
		{
			int playerId = playerIds[i];
			roster.PlayerAttempts[i] = (playerId != 0 && attempts.TryGetValue(playerId, out var attemptId)) ? attemptId : null;
		}
	}
}
