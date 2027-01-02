using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;
// Позиции транспорта, хост: снимки положения машин и рассылка — каждому клиенту то, что рядом с его камерой.
public partial class VehiclePositionStream
{
	private float _lastHostSend;

	private float _lastFullSend = -999f;

	private byte _lastSentGameSpeed = 1;

	private long _binSeq;

	private readonly Dictionary<int, HostSentState> _hostLastSent = new();

	// позиции снимаются сразу в стековую PositionEntry (бинарный путь): классы
	// VehiclePositionV2Dto/TrackRefDto нужны только LegacyDead-JSON-конверту,
	// а промежуточные аллокации стоили тику по 3–5 объектов на машину (аудит 002-F5)
	private readonly List<PositionEntry> _hostScratch = new();

	public long HostSnapshotsQueued;

	// метрики для MpDiagnostics: байты/сек считает читатель по HostBytesQueued
	// между двумя опросами, здесь — только мгновенные значения последнего тика
	public float HostLastEncodeMs;

	public int HostLastPacketVehicleCount;

	public int HostLastPacketPeerCount;

		// ── интерес по зоне КАМЕРЫ клиента (области камеры, не курсора).
	// Дельта-пакеты собираются ПЕР-ПИРНО: каждому — машины в его зоне; полный снимок (5 с)
	// по-прежнему всем и целиком — конвергенция дальних машин сохраняется. Гистерезис:
	// «в зоне» при дистанции ≤ ZoneRadiusUnits, держим в потоке ещё ZoneGraceSeconds
	// после выхода — машина на границе не мигает. Камера неизвестна/устарела → полный
	// поток этому пиру (бюджетно, ShouldInclude продолжает фильтровать стоящие).
	public string HostInterestSummary = "";

	// зум-масштабирование зоны (прото 30): дефолт камеры игры = 150 (границы зума 5..400);
	// радиус = 450·(dist/150), кламп [150..1200] — близкая камера сужает, дальняя расширяет
	private const float ReferenceCameraDistance = 150f;

	private const float MinZoneRadiusUnits = 150f;

	private const float MaxZoneRadiusUnits = 1200f;

	private readonly Dictionary<int, Dictionary<int, float>> _peerZoneLastNear = new();

	// когда машина вне зоны последний раз ушла пиру (FarRefreshSeconds): пир → машина → время
	private readonly Dictionary<int, Dictionary<int, float>> _peerFarSent = new();

	// длина машины по id с последнего захвата: длинным вне зоны нужен путь без пропусков стрелок
	private readonly Dictionary<int, float> _hostVehicleLengths = new();

	// машины вне зоны интереса едут пиру раз в столько секунд. Раньше — только полным снимком
	// раз в FullRefreshSeconds: за 5 с поезд на ×8 уходил на сотни метров и, войдя в зону,
	// перескакивал. Секунда оставляла длинный поезд без промежуточных точек на стрелке:
	// гость выбирал другую ветку и на следующем снимке прыгал на десятки метров. 4 Гц
	// (0.25 с; на ×8 фактически ограничено частотой позиций хоста) держит путь тела между
	// снимками достаточно коротким; интерес всё ещё экономит трафик.
	private const float FarRefreshSeconds = 0.25f;

	// состав длиннее этого — длинный поезд: его путь на стрелке укладывается в десятки метров,
	// поэтому вне зоны он получает позиции каждый тик хоста, как машина в камере.
	private const float LongTrainMeters = 30f;

	private const float LongTrainFarRefreshSeconds = 0.01f;

	private readonly List<PositionEntry> _peerScratch = new(128);

	// Хост: снять позиции прикреплённых машин и разослать — тем чаще, чем выше скорость игры
	// (HostSendIntervalSeconds: 4 Гц на ×1, до 12 Гц на ×3+). Раз в 5 с — полный снимок всем;
	// между ними — дельты, каждому пиру по зоне его камеры. Основной гейт частоты — тот же метод
	// в вызывающем VehicleSync.UpdateHost, но туда же попадаем и с флит-тика (FleetIntervalSeconds),
	// поэтому внутренний лимитер живёт им же, а не собственным литералом (аудит 094-F1).

	public void UpdateHost(NetSession net, List<Vehicle> all)
	{
		if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience() || all == null || all.Count == 0)
		{
			return;
		}
		float now = Time.unscaledTime;
		if (now - _lastHostSend < HostSendIntervalSeconds())
		{
			return;
		}
		_lastHostSend = now;
		// время кодирования раньше нигде не измерялось — без этого
		// нельзя было понять, сколько стоит текущая полная (без interest management) рассылка
		float realNow = Time.realtimeSinceStartup;
		try
		{
			bool fullRefresh = now - _lastFullSend >= FullRefreshSeconds;
			byte gameSpeed = CurrentGameSpeed();
			bool gameSpeedChanged = gameSpeed != _lastSentGameSpeed;
			_lastSentGameSpeed = gameSpeed;
			bool captureIncomplete = CaptureHostScratch(all, now, fullRefresh, gameSpeedChanged);
			if (fullRefresh)
			{
				DropStaleSeen();
			}
			if (_hostScratch.Count == 0)
			{
				HostLastPacketVehicleCount = 0;
				return;
			}
			// метку полного окна сдвигаем только при реальной отправке: пустой скрэтч
			// (все машины в депо/не захвачены) раньше молча сжигал 5-с окно конвергенции —
			// первый же тик с захваченной машиной теперь уходит полным снимком, а не
			// ждёт следующего окна (аудит 094-F6)
			if (fullRefresh)
			{
				_lastFullSend = now;
			}
			HostSnapshotsQueued++;
			var entries = _hostScratch.ToArray();
			if (fullRefresh)
			{
				BroadcastFullSnapshot(net, entries, now, gameSpeed, captureIncomplete);
			}
			else
			{
				SendZoneDeltas(net, entries, now, gameSpeed);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"VehiclePositionStream.UpdateHost failed: {ex.Message}");
		}
		finally
		{
			HostLastEncodeMs = (Time.realtimeSinceStartup - realNow) * 1000f;
		}
	}

	// без try/catch с fallback: Math.Round/Math.Max не выбрасывают, а «1» при
	// гипотетическом сбое молча ушла бы в заголовок пакета и разъехалась с реальной
	// скоростью игры у клиентов (аудит 094-F9)
	private static byte CurrentGameSpeed()
	{
		return (byte)Math.Max(0, (int)Math.Round(Time.timeScale));
	}

	/// <summary>Интервал отправки позиций с учётом скорости игры: на ×N машина между
	/// пакетами проходит в N раз больше пути, и редкие пакеты превращаются у клиента
	/// в рывки «тормоз — скачок». Отправка учащается до 12 Гц (×3 и выше); пауза
	/// не учащает — стоящий мир и так фильтруется ShouldInclude.</summary>
	public static float HostSendIntervalSeconds()
	{
		return SendIntervalSeconds / Mathf.Clamp(Time.timeScale, 1f, 3f);
	}

	// Наполняет _hostScratch позициями, которые надо отправить в этом тике.
	// true = на полном тике хотя бы одну прикреплённую машину захватить не удалось.
	private bool CaptureHostScratch(List<Vehicle> all, float now, bool fullRefresh, bool gameSpeedChanged)
	{
		_hostScratch.Clear();
		_hostVehicleLengths.Clear();
		// «полный» пакет решает, можно ли отбросить более старый как перекрытый
		// (NetSession.SendPeerItem) — если хоть одну прикреплённую машину не удалось
		// захватить на full-refresh тике, пакет неполный и НЕ должен считаться таковым,
		// иначе более старая дельта с её последним состоянием ушла бы без замены
		bool captureIncomplete = false;
		for (int i = 0; i < all.Count; i++)
		{
			var vehicle = all[i];
			if (vehicle == null || !vehicle.IsAttached)
			{
				continue;
			}
			_hostVehicleLengths[vehicle.Id] = vehicle.Length;
			try
			{
				if (CaptureOne(vehicle, out var position))
				{
					// per-фрагментные метки CaptureTime/GameSpeed были нужны только JSON-отправке
					// (LegacyDead): у бинарного формата метки одни на пакет — их несёт Pack.
					// HasStateStamp=true сохраняем: флаг едет в байты (flags|=4)
					position.HasStateStamp = true;
					// ключ связи нужен и дельта-фильтру, и NoteSent — строим его один раз
					// на машину за тик, а не по строке в каждом из них (аудит 094-F8)
					string connKey = ConnKeyOf(position);
					// раньше при истинном full-refresh, СОВПАВШЕМ со сменой скорости игры,
					// второе условие всё равно фильтровало по
					// ShouldInclude — недавно отправленная стоящая машина выпадала из
					// пакета, который ниже помечается как «полный» и вытесняет старые
					// дельты
					if ((fullRefresh || gameSpeedChanged || ShouldInclude(position, connKey, now))
						&& (fullRefresh || !gameSpeedChanged || position.Velocity > 0.01f || ShouldInclude(position, connKey, now)))
					{
						NoteSent(position, connKey, now);
						_hostScratch.Add(position);
					}
				}
				else if (fullRefresh)
				{
					captureIncomplete = true;
				}
			}
			catch (Exception ex)
			{
				if (fullRefresh)
				{
					captureIncomplete = true;
				}
				MpLog.Dbg($"VehiclePositionStream.CaptureHostScratch failed: {ex.Message}");
			}
		}
		return captureIncomplete;
	}

	// полный снимок — ВСЕМ и целиком: конвергенция дальних машин (план §фазы 6)
	private void BroadcastFullSnapshot(NetSession net, PositionEntry[] entries, float now, byte gameSpeed, bool captureIncomplete)
	{
		byte[] packed = PositionBinary.Pack(MultiplayerState.WorldInstanceId, _binSeq + 1, now, gameSpeed, entries, out var packedCount);
		bool isFullSnapshot = !captureIncomplete && packedCount == entries.Length;
		net.BroadcastPositionBinary(packed, _binSeq + 1, isFullSnapshot);
		_binSeq++;
		// бродкаст ставит копию payload в очередь КАЖДОМУ пиру — считаем на каждого,
		// той же базой, что и пер-пирные дельты ниже (аудит 094-F4)
		HostBytesQueued += (long)packed.Length * net.PeerCount;
		HostLastPacketPeerCount = net.PeerCount;
		HostLastPacketVehicleCount = _hostScratch.Count;
		PruneZoneStates(now);
		HostInterestSummary = $"full {entries.Length} шт";
	}

	// ФАЗА 6: дельты ПЕР-ПИРНО по зоне КАМЕРЫ. Камера неизвестна (устарела
	// >12 с по контракту CursorSync.CameraStaleSeconds) или интерес выключен → этому пиру полный
	// состав дельты. Гистерезис: в зоне ≤ZoneRadiusUnits, держим ZoneGraceSeconds.
	private void SendZoneDeltas(NetSession net, PositionEntry[] entries, float now, byte gameSpeed)
	{
		var summary = new StringBuilder();
		try
		{
			foreach (var peerObject in NetSession.PeerObjects)
			{
				// только допущенному соединению (после Hello): подключившемуся без Hello
				// уходил полный состав дельты каждый тик — камеры его игрока у хоста нет
				if (NetSession.AcceptsSessionState(peerObject.Key))
				{
					SendPeerZoneDelta(net, peerObject.Key, entries, now, gameSpeed, summary);
				}
			}
		}
		finally
		{
			// seq расходуется ровно один раз за тик даже при сбое пер-пирной отправки
			// на середине: без инкремента следующий тик переупаковал бы тот же seq,
			// и пиры, уже принявшие его, отбросили бы пакет как устаревший
			// (seq <= _lastAcceptedSeq, AcceptPacketTiming); сгоревший без отправки
			// номер безвреден — клиенту нужен только строгий рост (аудит 094-F7)
			_binSeq++;
		}
		HostLastPacketPeerCount = net.PeerCount;
		HostLastPacketVehicleCount = _hostScratch.Count;
		HostInterestSummary = summary.ToString();
	}

	private void SendPeerZoneDelta(NetSession net, int peerKey, PositionEntry[] entries, float now, byte gameSpeed, StringBuilder summary)
	{
		int playerId = PlayerRegistry.PlayerIdOfPeer(peerKey);
		Vector3 cam = default;
		float camDist = 0f;
		bool noCameraZone = !MpSettings.Data.HostInterestMgmt
			|| !CursorSync.TryGetPlayerCameraPosition(playerId, out cam, out _, out camDist);
		// радиус от зума игрока: без дистанции — базовый ZoneRadiusUnits
		float zoneRadius = (noCameraZone || camDist <= 0f)
			? ZoneRadiusUnits
			: Mathf.Clamp(ZoneRadiusUnits * (camDist / ReferenceCameraDistance), MinZoneRadiusUnits, MaxZoneRadiusUnits);
		// сравнение ниже идёт по квадрату дистанции — радиус возводим в квадрат отдельно,
		// чтобы имя каждой переменной соответствовало её значению (аудит 094-F11)
		float zoneRadiusSq = zoneRadius * zoneRadius;
		Dictionary<int, float> lastNearByVehicle = null;
		if (!noCameraZone)
		{
			if (!_peerZoneLastNear.TryGetValue(playerId, out lastNearByVehicle))
			{
				lastNearByVehicle = new Dictionary<int, float>();
				_peerZoneLastNear[playerId] = lastNearByVehicle;
			}
		}
		_peerScratch.Clear();
		// счётчики сводки P{id}:{в зоне}/{гистерезис}: каждая добавленная в пакет
		// машина инкрементирует ровно один, поэтому числа суммируются в объём пиру
		int inZoneCount = 0;
		int graceCount = 0;
		int farCount = 0;
		for (int i = 0; i < entries.Length; i++)
		{
			var position = entries[i];
			if (noCameraZone)
			{
				_peerScratch.Add(position);
				inZoneCount++;
				continue;
			}
			float dx = position.FrontX - cam.x;
			float dz = position.FrontZ - cam.z;
			if (dx * dx + dz * dz <= zoneRadiusSq)
			{
				lastNearByVehicle[position.VehicleId] = now;
				_peerScratch.Add(position);
				inZoneCount++;
			}
			else if (lastNearByVehicle.TryGetValue(position.VehicleId, out var lastNearAt) && now - lastNearAt < ZoneGraceSeconds)
			{
				_peerScratch.Add(position);
				graceCount++;
			}
			else if (DueFarRefresh(playerId, position.VehicleId, now, FarRefreshIntervalFor(position.VehicleId)))
			{
				_peerScratch.Add(position);
				farCount++;
			}
		}
		if (_peerScratch.Count == 0)
		{
			return;
		}
		var peerEntries = _peerScratch.ToArray();
		byte[] peerPacked = PositionBinary.Pack(MultiplayerState.WorldInstanceId, _binSeq + 1, now, gameSpeed, peerEntries, out var _);
		net.SendPeerPositionBinary(peerKey, peerPacked, _binSeq + 1, isFullSnapshot: false);
		HostBytesQueued += peerPacked.Length;
		summary.Append(' ').Append('P').Append(playerId).Append(':').Append(inZoneCount).Append('/')
			.Append(graceCount)
			.Append('/')
			.Append(farCount)
			.Append(noCameraZone ? " полный" : "");
	}

	/// <summary>Чистка зон интереса на полном тике: записи старше 30 с (машина снесена
	/// или давно вне зоны) удаляются; опустевший словарь убирается вместе с ключом
	/// пира — на дисконнект никто не подписан, а playerId выдаётся заново на каждый
	/// вход, иначе запись каждого ушедшего игрока жила бы до конца сессии.</summary>
	private float FarRefreshIntervalFor(int vehicleId)
	{
		return _hostVehicleLengths.TryGetValue(vehicleId, out float length) && length >= LongTrainMeters
			? LongTrainFarRefreshSeconds
			: FarRefreshSeconds;
	}

	private bool DueFarRefresh(int playerId, int vehicleId, float now, float interval)
	{
		if (!_peerFarSent.TryGetValue(playerId, out var sentAt))
		{
			sentAt = new Dictionary<int, float>();
			_peerFarSent[playerId] = sentAt;
		}
		if (sentAt.TryGetValue(vehicleId, out float last) && now - last < interval)
		{
			return false;
		}
		sentAt[vehicleId] = now;
		return true;
	}

	private void PruneZoneStates(float now)
	{
		PruneByAge(_peerZoneLastNear, now);
		PruneByAge(_peerFarSent, now);
	}

	private static void PruneByAge(Dictionary<int, Dictionary<int, float>> byPeer, float now)
	{
		List<int> stalePeers = null;
		foreach (var pair in byPeer)
		{
			List<int> stale = null;
			foreach (var entry in pair.Value)
			{
				if (now - entry.Value > 30f)
				{
					stale ??= new List<int>();
					stale.Add(entry.Key);
				}
			}
			if (stale != null)
			{
				foreach (int vehicleId in stale)
				{
					pair.Value.Remove(vehicleId);
				}
			}
			// пустой словарь подключённому пиру не нужен: гистерезис пуст,
			// SendPeerZoneDelta воссоздаст запись по мере надобности
			if (pair.Value.Count == 0)
			{
				stalePeers ??= new List<int>();
				stalePeers.Add(pair.Key);
			}
		}
		if (stalePeers != null)
		{
			foreach (int playerId in stalePeers)
			{
				byPeer.Remove(playerId);
			}
		}
	}

	private void DropStaleSeen()
	{
		if (_hostLastSent.Count == 0)
		{
			return;
		}
		List<int> stale = null;
		foreach (var pair in _hostLastSent)
		{
			if (Time.unscaledTime - pair.Value.LastIncludedAt > 7f)
			{
				stale ??= new List<int>();
				stale.Add(pair.Key);
			}
		}
		if (stale != null)
		{
			for (int i = 0; i < stale.Count; i++)
			{
				_hostLastSent.Remove(stale[i]);
			}
		}
	}

	private bool ShouldInclude(PositionEntry entry, string connKey, float now)
	{
		if (!_hostLastSent.TryGetValue(entry.VehicleId, out var lastSent))
		{
			return true;
		}
		if (!string.Equals(lastSent.ConnKey, connKey, StringComparison.Ordinal)
			|| Math.Abs(lastSent.Pos - entry.FrontPos) > ChangePosEpsilon
			|| Math.Abs(lastSent.Vel - entry.Velocity) > ChangeVelocityEpsilon
			|| lastSent.Flipped != entry.Flipped)
		{
			return true;
		}
		return now - lastSent.LastIncludedAt >= StoppedRepeatSeconds;
	}

	// записи _hostLastSent вне дельта-фильтра не читаются, поэтому базу «отправлено»
	// обновляем мутацией существующего HostSentState, а не новым экземпляром на машину
	// каждый тик (аудит 094-F8); connKey уже вычислен вызывающим — один на машину за тик
	private void NoteSent(PositionEntry entry, string connKey, float now)
	{
		if (!_hostLastSent.TryGetValue(entry.VehicleId, out var state))
		{
			state = new HostSentState();
			_hostLastSent[entry.VehicleId] = state;
		}
		state.ConnKey = connKey;
		state.Pos = entry.FrontPos;
		state.Vel = entry.Velocity;
		state.Flipped = entry.Flipped;
		state.LastIncludedAt = now;
	}

	// у структуры фронт есть всегда (CaptureOne без него возвращает false) —
	// отдельной ветки «-» для null-фронта, как у DTO-версии, не нужно
	private static string ConnKeyOf(PositionEntry entry)
	{
		return $"{entry.FrontAssetId}:{entry.FrontX}:{entry.FrontY}:{entry.FrontZ}:{entry.FrontRotation}:{entry.FrontConnectionIndex}";
	}

	// Захват позиции одной машины сразу в стековую PositionEntry, без промежуточных
	// VehiclePositionV2Dto/TrackRefDto/BuildingRefDto (аудит 002-F5): основной путь —
	// бинарный, а JSON-конверт №97 — LegacyDead-приёмник. Поля пути читаются напрямую,
	// как в BuildCapture.RefOf. false = фронт не захвачен: машина пропускается тиком,
	// а на full-refresh тике это помечает пакет неполным (логика вызывающего).
	private static bool CaptureOne(Vehicle vehicle, out PositionEntry entry)
	{
		entry = default;
		if (vehicle.FrontBound.Connection == null || vehicle.FrontBound.Connection.Track == null)
		{
			return false;
		}
		var frontBound = vehicle.FrontBound;
		try
		{
			var track = frontBound.Connection.Track;
			entry.FrontAssetId = track.AssetId;
			entry.FrontX = track.Position.X;
			entry.FrontY = track.Position.Y;
			entry.FrontZ = track.Position.Z;
			entry.FrontRotation = (byte)(int)track.Rotation;
			entry.FrontConnectionIndex = (byte)frontBound.Connection.Index;
			entry.FrontShape = BuildCapture.ShapeOf(track);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("VehiclePositionStream.CaptureOne", swallowed);
			return false;
		}
		// Mathf.Max не выбрасывает (аудит 094-F9); гипотетический сбой WorldVelocity
		// поймал бы пер-машинный catch в CaptureHostScratch, пометив полный пакет
		// неполным — честнее, чем молча отправить «стоит» с velocity=0
		// у разбитой машины игра оставляет последнюю скорость, и гость угадывал бы её путь дальше
		float velocity = vehicle.IsWrecked ? 0f : Mathf.Max(vehicle.WorldVelocity, 0f);
		try
		{
			var rearBound = vehicle.RearBound;
			if (rearBound.Connection != null && rearBound.Connection.Track != null)
			{
				var track = rearBound.Connection.Track;
				entry.RearAssetId = track.AssetId;
				entry.RearX = track.Position.X;
				entry.RearY = track.Position.Y;
				entry.RearZ = track.Position.Z;
				entry.RearRotation = (byte)(int)track.Rotation;
				entry.RearConnectionIndex = (byte)rearBound.Connection.Index;
				entry.RearShape = BuildCapture.ShapeOf(track);
				entry.RearPos = rearBound.Position;
				// последним, после успешного чтения всех полей: частичный тыл не отправляем
				entry.HasRear = true;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"VehiclePositionStream.CaptureOne failed: {ex.Message}");
		}
		entry.VehicleId = vehicle.Id;
		entry.FrontPos = frontBound.Position;
		entry.Flipped = vehicle.Flipped;
		entry.Velocity = velocity;
		entry.Stopped = velocity <= 0.01f;
		return true;
	}
}
