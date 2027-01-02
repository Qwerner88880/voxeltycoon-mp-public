using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;
// Позиции транспорта, клиент: приём пакетов, буфер снимков, интерполяция и постановка машин.
public partial class VehiclePositionStream
{
	// Базовая частота отправки = 4 Гц (0.25с) на скорости ×1; хост учащает отправку с ростом
	// скорости игры (HostSendIntervalSeconds, до 12 Гц). Клиент заранее темпа хоста не знает —
	// пол рендер-задержки и окно линейной экстраполяции подстраиваются по наблюдаемым
	// интервалам прихода пакетов (AdaptRenderDelay).
	private const float SendIntervalSeconds = 0.25f;

	private readonly Dictionary<int, Queue<ClientSample>> _buffers = new();

	private long _lastAcceptedSeq;

	private string _lastWorldId;

	private readonly Queue<float> _clockSamples = new(8);

	private float _lastDelayAdaptAt;

	private float _lastArrivalAt;

	private readonly Queue<float> _arrivalGaps = new(8);

	// окно линейной экстраполяции: растягивается по наблюдаемому темпу потока — при редких
	// пакетах экспоненциальное торможение с 0.25с останавливало машину задолго до снимка
	private float _extrapolationWindow = ExtrapolationCapSeconds;

	// последняя пауза хоста на шкале отрисовки: за это время машины по догадке не едут
	private float _hostPauseFrom = float.MaxValue;

	private float _hostPauseTo = float.MaxValue;

	private bool _hostPaused;

	// переиспользуемый буфер сортировки окна интервалов (аллокации в кадровом пути недопустимы)
	private readonly List<float> _gapSortBuffer = new(8);

	// медиана интервала прихода пакетов — диагностика POS HEALTH(client), 0 до набора окна
	public float ClientMedianArrivalGapMs;

	public long ClientPacketsReceived;

	public long ClientEmptyPackets;

	public long ClientStaleDiscarded;

	public long ClientForeignWorldDiscarded;

	// битый заголовок/JSON, несовместимая версия формата, NaN в штампах —
	// отброс, который без счётчика неотличим от «трафика нет»
	public long ClientMalformedPackets;

	public long ClientInterpolated;

	public long ClientExtrapolated;

	public long ClientChainFallbacks;

	public long ClientHardCorrections;

	public long ClientForkStops;

	// кадры, проведённые на месте в ожидании разворота (пары снимков «до → после»)
	public long ClientReversalHolds;

	// живой прогон, детектор скачков: число шагов отрисовки больше возможного за кадр,
	// наибольший из них (м) и момент последней записи по машине
	public long ClientJumps;

	public float ClientMaxJump;

	private readonly Dictionary<int, float> _jumpLogAt = new();

	// известные предшественники связей каждой машины: на связь B машина приехала с связи A
	// (обе — по ходу движения). Постановка на пути ищет предыдущую связь перебором продолжений
	// и на конце с несколькими продолжениями тянет случайное
	// (TrackUnit.SelectPreviousConnection, SelectFirstConnection никто не выставляет):
	// в одиночке так бывает один раз — при постановке на путь, а у гостя мод ставит машину
	// каждый кадр, и тело поезда на стрелке перескакивало с ветки на ветку каждый кадр.
	// Слабые ключи: таблица уходит вместе с машиной
	private readonly ConditionalWeakTable<TrackUnit, Dictionary<TrackConnection, TrackConnection>> _cameFrom = new();

	// Фактические пары «связь → связь сзади», увиденные в движении головы (передняя граница
	// перешла с A на B). Это не догадка поиска пути: на стрелке Дейкстра может выбрать другую
	// ветку той же длины, и её запись затирала настоящую — хвост длинного поезда уходил на
	// чужую ветку (скачки 24–38 м, прогон 20261215-115219). Фактические пары не перезаписываются
	// выводом и переживают очистку таблицы предшественников; слабые ключи — как у _cameFrom.
	private ConditionalWeakTable<TrackUnit, Dictionary<TrackConnection, TrackConnection>> _actualBody = new();

	// порядок добавления фактических пар — чтобы держать карту в пределах тела, а не копить
	// все пройденные за сессию связи (иначе она растёт без предела и тащит хвост за собой)
	private ConditionalWeakTable<TrackUnit, Queue<TrackConnection>> _actualOrder = new();

	public float ClientLastProcessingMs;

	public void HandlePositionBinary(byte[] data)
	{
		float realNow = Time.realtimeSinceStartup;
		try
		{
			// мир сменился (реконнект/новый хост) — СБРОС seq:
			// без этого новый хост с seq от 1 заморожен навсегда против старого
			// _lastAcceptedSeq в тысячах. Проверяем ДО TryUnpack (worldHash).
			// Классификация зеркалит JSON-путь (ClassifyPacketWorld): чужой мир —
			// тихий отброс без сброса состояния; битый заголовок — тоже (malformed).
			if (!PositionBinary.TryPeekWorldHash(data, out ulong packetWorldHash))
			{
				ClientMalformedPackets++;
				return;
			}
			ulong numWorldHash = PositionBinary.Fnv1a(MultiplayerState.WorldInstanceId);
			if (packetWorldHash != numWorldHash)
			{
				ClientForeignWorldDiscarded++;
				return;
			}
			if (!string.Equals(_lastWorldId, MultiplayerState.WorldInstanceId, StringComparison.Ordinal))
			{
				ResetClientState(MultiplayerState.WorldInstanceId);
			}
			if (!PositionBinary.TryUnpack(data, MultiplayerState.WorldInstanceId,
				out var seq, out var captureReal, out var gameSpeed, out var entries))
			{
				// версия формата/NaN в штампах: хеш мира уже сверен peek'ом выше
				ClientMalformedPackets++;
				return;
			}
			if (!AcceptPacketTiming(seq, captureReal, out float now))
			{
				return;
			}
			if (entries == null || entries.Length == 0)
			{
				ClientEmptyPackets++;
				return;
			}
			for (int i = 0; i < entries.Length; i++)
			{
				var position = entries[i];
				if (position.FrontAssetId != 0 && ShouldAcceptPosition(position.VehicleId))
				{
					// у бинарного формата per-entry штампов нет: captureReal/gameSpeed
					// одни на весь пакет, флаг HasStateStamp здесь ничего не выбирает
					// (per-entry выбор есть только в JSON-пути ниже)
					EnqueueSample(position.VehicleId, new ClientSample
					{
						CaptureTime = captureReal,
						ReceiveTime = now,
						Front = new TrackRefDto
						{
							AssetId = position.FrontAssetId,
							X = position.FrontX,
							Y = position.FrontY,
							Z = position.FrontZ,
							Rotation = position.FrontRotation,
							Shape = position.FrontShape,
							ConnectionIndex = position.FrontConnectionIndex
						},
						FrontPos = position.FrontPos,
						Tail = TailOf(RearRefOf(position), position.RearPos),
						Velocity = VehicleSync.SanitizeVelocityPublic(position.Velocity),
						GameSpeed = gameSpeed,
						Flipped = position.Flipped,
						Stopped = position.Stopped
					});
				}
			}
			ClientPacketsReceived++;
		}
		catch (Exception ex)
		{
			// клиент: один бинарный пакет позиций; следующий пакет того же стрима доедет
			MpLog.Swallowed("VehiclePositionStream.HandlePositionBinary", ex);
		}
		finally
		{
			ClientLastProcessingMs = (Time.realtimeSinceStartup - realNow) * 1000f;
		}
	}

	public void HandlePositionJson(string json)
	{
		float realNow = Time.realtimeSinceStartup;
		try
		{
			var packet = MpJson.Deserialize<VehiclePositionsPacketDto>(json);
			if (packet == null || packet.FormatVersion != 1)
			{
				// битый JSON или несовместимая версия DTO
				ClientMalformedPackets++;
				return;
			}
			switch (ClassifyPacketWorld(packet.WorldInstanceId, MultiplayerState.WorldInstanceId, _lastWorldId))
			{
				case 1:
					ClientForeignWorldDiscarded++;
					return;
				case 2:
					ResetClientState(packet.WorldInstanceId);
					break;
			}
			if (!AcceptPacketTiming(packet.SnapshotSeq, packet.CaptureTime, out float now))
			{
				return;
			}
			if (packet.Vehicles == null || packet.Vehicles.Length == 0)
			{
				ClientEmptyPackets++;
				return;
			}
			for (int i = 0; i < packet.Vehicles.Length; i++)
			{
				var position = packet.Vehicles[i];
				// гейт записи единый с бинарным путём (там FrontAssetId != 0):
				// снимок без ассета связи не резолвится вообще, а слот буфера занял бы
				if (position != null
					&& position.Front != null
					&& position.Front.AssetId != 0
					&& ShouldAcceptPosition(position.VehicleId))
				{
					EnqueueSample(position.VehicleId, new ClientSample
					{
						CaptureTime = FragmentStampTime(position, packet),
						ReceiveTime = now,
						Front = position.Front,
						FrontPos = position.FrontPos,
						Tail = TailOf(position.Rear, position.RearPos),
						Velocity = VehicleSync.SanitizeVelocityPublic(position.Velocity),
						GameSpeed = FragmentStampSpeed(position, packet),
						Flipped = position.Flipped,
						Stopped = position.Stopped
					});
				}
			}
			ClientPacketsReceived++;
		}
		catch (Exception ex)
		{
			// клиент: один JSON-пакет позиций; следующий пакет того же стрима доедет
			MpLog.Swallowed("VehiclePositionStream.HandlePositionJson", ex);
		}
		finally
		{
			ClientLastProcessingMs = (Time.realtimeSinceStartup - realNow) * 1000f;
		}
	}

	/// <summary>
	/// Общий хвост приёмников kind 4/5 после проверки мира: stale-гейт seq,
	/// отметка прибытия и часовая проба «хост→клиент». Раньше это были две
	/// копии в Handle-методах, успевшие разойтись. false — пакет устарел
	/// (ClientStaleDiscarded), вызывающий молча выходит.
	/// </summary>
	private bool AcceptPacketTiming(long seq, float captureReal, out float now)
	{
		if (seq <= _lastAcceptedSeq)
		{
			now = 0f;
			ClientStaleDiscarded++;
			return false;
		}
		_lastAcceptedSeq = seq;
		now = Time.unscaledTime;
		NoteArrival(now);
		// окно из 8 проб, смещение = минимум («смещение часов + минимальная
		// задержка»): положительные выбросы задержки не завышают оценку
		float clockSampleNow = now - captureReal;
		_clockSamples.Enqueue(clockSampleNow);
		while (_clockSamples.Count > 8)
		{
			_clockSamples.Dequeue();
		}
		float minClockSample = clockSampleNow;
		foreach (float clockSample in _clockSamples)
		{
			if (clockSample < minClockSample)
			{
				minClockSample = clockSample;
			}
		}
		_clockOffset = minClockSample;
		return true;
	}

	/// <summary>Снимок в кольцевой буфер машины (≤4): буфер создаётся первым
	/// снимком, старейший вытесняется при переполнении.</summary>
	private void EnqueueSample(int vehicleId, ClientSample sample)
	{
		if (!_buffers.TryGetValue(vehicleId, out var samples))
		{
			samples = new Queue<ClientSample>(4);
			_buffers[vehicleId] = samples;
		}
		samples.Enqueue(sample);
		while (samples.Count > 4)
		{
			samples.Dequeue();
		}
	}

	private void NoteArrival(float arrival)
	{
		if (_lastArrivalAt > 0f)
		{
			float gap = arrival - _lastArrivalAt;
			if (gap is >= 0f and < FullRefreshSeconds)
			{
				_arrivalGaps.Enqueue(gap);
				while (_arrivalGaps.Count > 8)
				{
					_arrivalGaps.Dequeue();
				}
			}
		}
		_lastArrivalAt = arrival;
	}

	private void AdaptRenderDelay()
	{
		float now = Time.unscaledTime;
		if (now - _lastDelayAdaptAt < 1f || _arrivalGaps.Count < 4)
		{
			return;
		}
		_lastDelayAdaptAt = now;
		// Разброс и темп — по медиане/квартилям окна, а не max−min: двухсекундные паузы
		// повторов стоящих машин и разовые штормы кадров хоста — не джиттер живого потока,
		// и с max−min задержка отрисовки упиралась в потолок 0.5с всегда
		_gapSortBuffer.Clear();
		foreach (float arrivalGap in _arrivalGaps)
		{
			_gapSortBuffer.Add(arrivalGap);
		}
		_gapSortBuffer.Sort();
		int count = _gapSortBuffer.Count;
		float medianGap = _gapSortBuffer[count / 2];
		ClientMedianArrivalGapMs = medianGap * 1000f;
		float spread = _gapSortBuffer[count * 3 / 4] - _gapSortBuffer[count / 4];
		// окно линейной экстраполяции ≈ 1.5× наблюдаемого темпа (0.25–1с): при редких
		// пакетах машина едет линейно до следующего снимка, а не тормозит экспонентой
		_extrapolationWindow = Mathf.Clamp(medianGap * 1.5f, ExtrapolationCapSeconds, 1f);
		// пол — один наблюдаемый интервал потока (при ускоренной отправке на высокой
		// скорости игры меньшая задержка держит интерполяцию рабочей); потолок 0.5с
		float floor = Mathf.Clamp(medianGap + 0.03f, 0.08f, 0.5f);
		float targetDelay = Mathf.Min(0.5f, Mathf.Max(floor, 0.15f + 1.5f * spread));
		_renderDelay += (targetDelay - _renderDelay) * RenderDelaySmoothing;
	}

	public void ForgetVehicle(int vehicleId)
	{
		// при заезде в депо/отцепе позиционный буфер обязан умирать сразу:
		// его хвост жил ещё ~10с и рендерился, а ApplyRender оживлял вагон
		// (SetActive(true)+Attach) — вагон-призрак ехал по рельсам из депо
		_buffers.Remove(vehicleId);
		_aheadHoldSince.Remove(vehicleId);
	}

	/// <summary>Позиция вагона, стоящего в депо, устарела по определению (in-flight
	/// кадр обогнал сообщение о членстве в депо): не буферизуем и вычищаем хвост.</summary>
	private bool ShouldAcceptPosition(int vehicleId)
	{
		var vehicle = VehicleSync.FindVehiclePublic(vehicleId);
		if (vehicle != null && vehicle.Depot != null)
		{
			_buffers.Remove(vehicleId);
			return false;
		}
		return true;
	}

	public void ResetClientState(string worldId = null)
	{
		_buffers.Clear();
		_hostBody.Clear();
		_actualBody = new ConditionalWeakTable<TrackUnit, Dictionary<TrackConnection, TrackConnection>>();
		_actualOrder = new ConditionalWeakTable<TrackUnit, Queue<TrackConnection>>();
		_aheadHoldSince.Clear();
		_clockSamples.Clear();
		_arrivalGaps.Clear();
		_clockOffset = float.MaxValue;
		_shownHostNow = float.MinValue;
		_lastAcceptedSeq = 0;
		_lastWorldId = worldId ?? MultiplayerState.WorldInstanceId;
		_lastArrivalAt = 0f;
		_extrapolationWindow = ExtrapolationCapSeconds;
		_hostPauseFrom = float.MaxValue;
		_hostPauseTo = float.MaxValue;
		_hostPaused = false;
		ClientMedianArrivalGapMs = 0f;
		MpLog.Info($"VehiclePositionStream: client state reset (world={_lastWorldId})");
	}

	// Поставить машину туда, где её последний раз видел хост
	public void PlaceAtHost(Vehicle vehicle)
	{
		if (!vehicle.IsAttached || !_buffers.TryGetValue(vehicle.Id, out var samples) || samples.Count == 0)
		{
			return;
		}
		ClientSample last = null;
		foreach (var sample in samples)
		{
			last = sample;
		}
		var connection = ResolveCached(last);
		if (connection == null)
		{
			return;
		}
		ApplyRender(vehicle, connection, last.FrontPos, last, null);
		for (int i = 0; i < vehicle.Units.Count; i++)
		{
			vehicle.Units[i].UpdatePosition();
		}
	}

	public void UpdateClient(Func<int, Vehicle> findVehicle)
	{
		if (_buffers.Count == 0)
		{
			return;
		}
		AdaptRenderDelay();
		if (_clockOffset == float.MaxValue)
		{
			return;
		}
		float hostNow = ShownTime(Time.unscaledTime - _clockOffset - _renderDelay, _shownHostNow);
		_shownHostNow = hostNow;
		TrackHostPause(TimeSyncState.HostForcedPause == true || TimeSyncState.HostTimeScale <= 0.01f, hostNow);
		List<int> stale = null;
		foreach (var buffer in _buffers)
		{
			var samples = buffer.Value;
			while (samples.Count > 0 && hostNow - samples.Peek().CaptureTime > 10f)
			{
				samples.Dequeue();
			}
			if (samples.Count == 0)
			{
				stale ??= new List<int>();
				stale.Add(buffer.Key);
				continue;
			}
			var vehicle = findVehicle(buffer.Key);
			if (vehicle == null)
			{
				if (Time.unscaledTime - LastReceive(samples) > FullRefreshSeconds)
				{
					stale ??= new List<int>();
					stale.Add(buffer.Key);
				}
			}
			else
			{
				RenderVehicle(vehicle, samples, hostNow);
			}
		}
		if (stale != null)
		{
			for (int i = 0; i < stale.Count; i++)
			{
				_buffers.Remove(stale[i]);
			}
		}
	}

	// Хост ставит игру на паузу и замирает на время сохранения: снимков нет, а гость катил бы машины
	// дальше по догадке и потом возвращал бы их рывком
	private void TrackHostPause(bool paused, float hostNow)
	{
		if (paused && !_hostPaused)
		{
			_hostPauseFrom = hostNow;
		}
		if (paused || _hostPaused)
		{
			_hostPauseTo = hostNow;
		}
		_hostPaused = paused;
	}

	/// <summary>Сколько секунд после снимка машина ехала: время паузы хоста вычтено, поэтому и после
	/// её снятия догадка продолжается с места остановки. Покрыто PositionStreamTests.</summary>
	public static float DrivenSeconds(float captureTime, float hostNow, float pauseFrom, float pauseTo)
	{
		float paused = Math.Min(hostNow, pauseTo) - Math.Max(captureTime, pauseFrom);
		return hostNow - captureTime - Math.Max(0f, paused);
	}

	private static float LastReceive(Queue<ClientSample> q)
	{
		float latest = 0f;
		foreach (var sample in q)
		{
			if (sample.ReceiveTime > latest)
			{
				latest = sample.ReceiveTime;
			}
		}
		return latest;
	}

	private void RenderVehicle(Vehicle vehicle, Queue<ClientSample> q, float hostNow)
	{
		// очередь снимков упорядочена по CaptureTime (FIFO): база — последний снимок
		// не новее hostNow — и её соседи находятся одним проходом по очереди,
		// без покадровой аллокации (прежде каждый кадр делался q.ToArray())
		ClientSample prev = null;
		ClientSample sample = null;
		ClientSample nextSample = null;
		using var enumerator = q.GetEnumerator();
		while (enumerator.MoveNext())
		{
			var current = enumerator.Current;
			if (current.CaptureTime > hostNow)
			{
				nextSample = current;
				break;
			}
			prev = sample;
			sample = current;
		}
		if (sample == null)
		{
			// hostNow младше всех снимков (прогрев после сброса): база — старейший,
			// «следующий» — второй снимок очереди (как при базовом индексе 0)
			sample = nextSample;
			nextSample = enumerator.MoveNext() ? enumerator.Current : null;
			prev = null;
		}
		var connection = ResolveCached(sample);
		if (connection == null)
		{
			return;
		}
		TrackConnection outConn;
		float outPos;
		if (nextSample != null)
		{
			float span = nextSample.CaptureTime - sample.CaptureTime;
			float k = span > 0.0001f ? Mathf.Clamp01((hostNow - sample.CaptureTime) / span) : 1f;
			bool hold = ReversedBetween(sample, nextSample) || TeleportedBetween(sample, nextSample)
				|| SwappedEndsBetween(sample, nextSample);
			if (hold)
			{
				ClientReversalHolds++;
			}
			if (InterpolateAlongChain(sample, connection, nextSample, k, hold, out outConn, out outPos))
			{
				ClientInterpolated++;
			}
			else
			{
				// неудача цепочки: стоим на базовом снимке — симметрично стопу на
				// развилке ниже. Прыжок на следующий снимок уводил машину в будущее
				// рывками (неудача кэшируется на всю пару снимков); догоняющий
				// скачок случится сам, когда следующий снимок станет базой
				outConn = connection;
				outPos = sample.FrontPos;
				if (ResolveCached(nextSample) != null)
				{
					// оба конца резолвятся, а путь между ними не нашёлся
					ClientChainFallbacks++;
				}
			}
		}
		else
		{
			float overSeconds = DrivenSeconds(sample.CaptureTime, hostNow, _hostPauseFrom, _hostPauseTo);
			if (sample.Stopped || sample.Velocity <= 0.01f)
			{
				outConn = connection;
				outPos = sample.FrontPos;
			}
			else
			{
				float distance = SmoothStopDistance(
					sample.Velocity * Math.Max(0, (int)sample.GameSpeed), overSeconds, _extrapolationWindow);
				int dirSign = DirectionSign(prev, sample);
				if (dirSign == 0)
				{
					dirSign = TransformDirectionSign(vehicle, connection);
				}
				// успех = машина реально уехала с позиции снимка (тупик — тоже успех:
				// доехали до конца связи); развилка оставляет машину на снимке, эпизод
				// считает только forkStops — иначе extrapolated задваивается со стопами
				if (AdvanceAlong(connection, sample.FrontPos, distance, dirSign, out outConn, out outPos))
				{
					ClientExtrapolated++;
				}
				else
				{
					outConn = connection;
					outPos = sample.FrontPos;
					ClientForkStops++;
				}
			}
		}
		if (sample.ChainTo == nextSample)
		{
			// цепочка пары — пройденный путь: запомнить, с какой связи машина приехала на каждую
			NoteChain(vehicle, sample.Chain, forward: true);
		}
		SmoothTowardsTarget(vehicle, sample, nextSample, ref outConn, ref outPos);
		ApplyRender(vehicle, outConn, outPos, sample, nextSample);
	}

	/// <summary>Время хоста, на которое ставить машины. Связь замедлилась, и оценка задержки выросла скачком: часы показа
	/// ушли бы назад, а с ними на кадр дёрнулись бы задним ходом все машины. Поэтому ждём на месте, пока время догонит;
	/// отстали сильно — связь стояла, показываем как есть. Чистая функция — покрыто PositionStreamTests.</summary>
	public static float ShownTime(float hostNow, float shownBefore)
	{
		return hostNow < shownBefore && shownBefore - hostNow < MaxClockHoldSeconds ? shownBefore : hostNow;
	}

	public static int ClassifyPacketWorld(string packetWorld, string localWorld, string lastServedWorld)
	{
		if (!string.Equals(packetWorld, localWorld, StringComparison.Ordinal))
		{
			return 1;
		}
		if (!string.Equals(lastServedWorld, localWorld, StringComparison.Ordinal))
		{
			return 2;
		}
		return 0;
	}

	/// <summary>Метка времени состояния фрагмента: собственная при HasStateStamp (V2),
	/// иначе — общая метка пакета (легаси-фолбэк). Покрыто PositionStreamTests.</summary>
	public static float FragmentStampTime(VehiclePositionV2Dto fragment, VehiclePositionsPacketDto packet)
	{
		return fragment.HasStateStamp ? fragment.CaptureTime : packet.CaptureTime;
	}

	/// <summary>Скорость игры фрагмента: собственная при HasStateStamp (V2), иначе —
	/// общая скорость пакета. Пауза (0) — валидное значение, не признак фолбэка.</summary>
	public static byte FragmentStampSpeed(VehiclePositionV2Dto fragment, VehiclePositionsPacketDto packet)
	{
		return fragment.HasStateStamp ? fragment.GameSpeed : packet.GameSpeed;
	}

	// Длина тела по связям у хоста короче vehicle.Length на кривых (сцепки
	// сжимаются: chain 52,0 при len 55,2 на стыке у z=96): постановка от головы
	// на полную длину уводит хвост за хостовый на величину расхождения. Цель
	// сдвигается вперёд по ходу на половину расхождения — ошибка распределяется
	// между головой и хвостом (минимум максимума), на прямых расхождение ~0.
	// Сдвиг насыщается плавно (5*tanh(delta/10)) и идёт через AdvanceAlong —
	// без порогов-ступенек и без обрезки границей связи.
	// Звать ДО засева предшественников: AdvanceAlong может перевести переднюю границу
	// на следующую связь (стык/стрелка), и запись «откуда приехали» обязана относиться
	// уже к ней. Иначе у новой связи оставалась запись прошлого круга, игра выбирала
	// предыдущую ветку случайно, хвост ложился на чужой путь, а центр прыгал на ~30 м
	// (late5 15.12: vehicle=5, len 55.2, TAIL OFF 55 м, POS JUMP 29.8 м).
	private void ShiftPlacementByLengthDelta(Vehicle vehicle, ClientSample a, ClientSample b, ref TrackConnection conn, ref float pos)
	{
		if (a.Tail == null || a.Tail.ChainTotal <= 0f)
		{
			return;
		}
		float shift = LengthShift(a.Tail.ChainTotal, vehicle.Length);
		if (shift <= 0f)
		{
			return;
		}
		int dir = DirectionSign(a, b);
		if (dir == 0)
		{
			dir = TransformDirectionSign(vehicle, conn);
		}
		if (AdvanceAlong(conn, pos, shift, dir, out var shiftedConn, out float shiftedPos))
		{
			conn = shiftedConn;
			pos = shiftedPos;
		}
	}

	private readonly ConditionalWeakTable<TrackUnit, VehicleEffort.Pace> _pace = new();

	private void ApplyRender(Vehicle vehicle, TrackConnection conn, float pos, ClientSample a, ClientSample b)
	{
		try
		{
			if (!vehicle.IsAttached)
			{
				vehicle.gameObject.SetActive(true);
				vehicle.Flipped = a.Flipped;
				vehicle.Attach(new TrackPosition(conn, Mathf.Clamp01(pos)));
				ClientHardCorrections++;
				return;
			}
			// прежний центр машины (середина между её границами): на развороте в тупике передняя
			// граница встаёт на место задней, а сама машина не двигается — шаг по фронту читался
			// бы как скачок на длину поезда. Без связи у границы шаг не измерить (расчёт от нуля
			// инкрементировал бы ClientHardCorrections каждый кадр)
			Vector3? centerBefore = CenterOf(vehicle);
			// Flipped — простое свойство без побочных эффектов: ориентацию
			// пересчитывает Place, поэтому флаг меняем ДО него, а его смена
			// сама открывает гейт — иначе развёрнутая стоящая машина (позиция и
			// связь стабильны) рендерилась бы в старую сторону до движения
			bool flipChanged = vehicle.Flipped != a.Flipped;
			if (flipChanged)
			{
				vehicle.Flipped = a.Flipped;
			}
			if (flipChanged
				|| vehicle.FrontBound.Connection != conn
				|| Math.Abs(vehicle.FrontBound.Position - pos) >= 0.0005f)
			{
			ShiftPlacementByLengthDelta(vehicle, a, b, ref conn, ref pos);
			TrackConnection left = vehicle.FrontBound.Connection;
			ResetActualPredecessorsIfNeeded(vehicle, a, b, flipChanged);
			TrimPredecessors(vehicle);
			SeedPredecessors(vehicle, conn, pos);
			// до постановки: у новой связи могла остаться запись прошлого круга (приехал с другой
			// ветки стрелки), и на этот кадр хвост лёг бы по ней — прыжок на 16 м у поезда, чья
			// голова у хоста стоит ровно в конце связи перед стрелкой, а у гостя уже за ней
			if (left != null && left != conn)
			{
				NoteEnteredConnection(vehicle, left, conn);
			}
			NoteHostTail(vehicle, a);
			TrackPosition frontBefore = vehicle.FrontBound;
			TrackPosition rearBefore = vehicle.RearBound;
			TrackUnitPaths.PlaceAttached(vehicle, new TrackPosition(conn, Mathf.Clamp01(pos)));
			_tailFixSkipFlip = flipChanged;
			CorrectTailIfNeeded(vehicle, a, b, conn, pos);
			Vector3? centerAfter = CenterOf(vehicle);
			if (LiveTest.Active)
			{
				MeasureTail(vehicle, a, conn, pos);
				MeasureHead(vehicle, a);
			}
			if (centerBefore.HasValue && centerAfter.HasValue)
			{
				float step = (centerAfter.Value - centerBefore.Value).magnitude;
				if (step > HardSnapMeters)
				{
					ClientHardCorrections++;
				}
				if (LiveTest.Active)
				{
					float speed = (b?.Velocity ?? a.Velocity) * Math.Max(0, (int)a.GameSpeed);
					bool swappedVsGuest = SwapExcused(step, speed, frontBefore, rearBefore, a);
					MeasureRenderStep(vehicle.Id, step, speed, flipChanged || swappedVsGuest || ReversedBetween(a, b) || TeleportedBetween(a, b),
						b == null ? "extrapolation" : "interpolation");
				}
			}

				float worldVelocity = b?.Velocity ?? a.Velocity;
				VehicleSync.SetVelocityPublic(vehicle, worldVelocity);
				VehicleEffort.Update(vehicle, _pace.GetOrCreateValue(vehicle));
				// после всей постановки: замер не должен влиять на неё
				ProbeRender(vehicle, a, b, new RenderStep(centerBefore, centerAfter, frontBefore, rearBefore, flipChanged));
			}
		}
		catch (Exception ex)
		{
			VehicleSync.ComplainOncePublic(vehicle.Id, $"ApplyRender failed: {ex.Message}");
		}
	}

	// середина машины в мире — по её границам; null — граница без связи (машина не на пути)
	/// <summary>Предшественник связи для постановки тела: связь, с которой машина приехала на
	/// эту (обе — по ходу движения), или null — тогда игра выбирает сама.</summary>
	public TrackConnection KnownPredecessorOf(TrackUnit unit, TrackConnection connection)
	{
		if (unit == null || connection == null || !_cameFrom.TryGetValue(unit, out var known))
		{
			return null;
		}
		if (known.TryGetValue(connection, out TrackConnection previous)
			&& previous != null
			&& previous != connection
			&& previous != connection.InnerConnection
			&& previous.Track != null
			&& previous.Track.IsBuilt
			&& (IsHostBodyPair(unit, connection, previous)
				|| (connection.OuterConnections != null && connection.OuterConnections.Contains(previous.InnerConnection))))
		{
			return previous;
		}
		return null;
	}

	// путь машины по сообщению хоста (перед → зад) — до постановки на путь: тело ляжет по нему
	public void SeedFromSpan(TrackUnit unit, TrackConnection front, float frontPos, TrackConnection rear, float rearPos)
	{
		if (unit == null || front == null || rear == null)
		{
			return;
		}
		NoteChain(unit, BuildChain(front, frontPos, rear, rearPos, unit.Length + SeedSlackMeters, out _), forward: false);
	}

	// чистая часть для patchtest: шаг цепочки пройден по направлению связи, если выход дальше входа
	public static bool WalkedAlongConnection(float entryPos, float exitPos)
	{
		return exitPos > entryPos;
	}

	// связь шага в направлении хода: по направлению самой связи (forward) или против него
	private static TrackConnection TravelConnection(ChainHop hop, bool forward)
	{
		return WalkedAlongConnection(hop.EntryPos, hop.ExitPos) == forward ? hop.Conn : hop.Conn.InnerConnection;
	}

	// цепочка — пройденный путь: каждая связь получила машину с предыдущей. forward — цепочка
	// идёт по ходу движения (снимок → снимок), иначе — от передней границы к задней
	private void NoteChain(TrackUnit unit, List<ChainHop> chain, bool forward)
	{
		if (unit == null || chain == null || chain.Count < 2)
		{
			return;
		}
		for (int i = 1; i < chain.Count; i++)
		{
			ChainHop from = forward ? chain[i - 1] : chain[i];
			ChainHop to = forward ? chain[i] : chain[i - 1];
			if (from.Conn == null || to.Conn == null)
			{
				continue;
			}
			TrackConnection entered = TravelConnection(to, forward);
			TrackConnection left = TravelConnection(from, forward);
			// поиск пути может развернуться на стрелке: такая пара — не «откуда приехал»
			// и затирала бы верную запись, а игра вместо неё выбирала ветку жребием
			if (entered.OuterConnections != null && entered.OuterConnections.Contains(left.InnerConnection))
			{
				NoteCameFrom(unit, entered, left);
			}
		}
	}

	// одна запись таблицы; ссылка связи на саму себя — «предшественник неизвестен» (поиск
	// уже был и не нашёл: до смены связи он не повторяется каждый кадр)
	private bool NoteCameFrom(TrackUnit unit, TrackConnection connection, TrackConnection previous, bool actual = false)
	{
		if (unit == null || connection == null || previous == null)
		{
			return false;
		}
		// факт сильнее вывода: Дейкстра на стрелке не должна затирать увиденную ветку
		if (!actual
			&& _actualBody.TryGetValue(unit, out var actualKnown)
			&& actualKnown.TryGetValue(connection, out var actualPrevious)
			&& actualPrevious != null
			&& !ReferenceEquals(actualPrevious, previous))
		{
			return false;
		}
		if (actual)
		{
			if (!_actualBody.TryGetValue(unit, out actualKnown))
			{
				actualKnown = new Dictionary<TrackConnection, TrackConnection>();
				_actualBody.Add(unit, actualKnown);
			}
			if (!_actualOrder.TryGetValue(unit, out var actualOrder))
			{
				actualOrder = new Queue<TrackConnection>();
				_actualOrder.Add(unit, actualOrder);
			}
			if (!actualKnown.ContainsKey(connection))
			{
				actualOrder.Enqueue(connection);
			}
			actualKnown[connection] = previous;
			while (actualKnown.Count > MaxKnownPredecessors / 2 && actualOrder.Count > 0)
			{
				actualKnown.Remove(actualOrder.Dequeue());
			}
		}
		if (!_cameFrom.TryGetValue(unit, out var known))
		{
			known = new Dictionary<TrackConnection, TrackConnection>();
			_cameFrom.Add(unit, known);
		}
		else if (known.Count >= MaxKnownPredecessors * PredecessorHardCapFactor && !known.ContainsKey(connection))
		{
			// аварийный предел для юнитов, которых не обрезает TrimPredecessors
			known.Clear();
			ReapplyActualPredecessors(unit, known);
		}
		if (!known.TryGetValue(connection, out TrackConnection current) || !ReferenceEquals(current, previous))
		{
			known[connection] = previous;
		}
		return true;
	}

	// Фактические пары текущего тела — единственное, что нельзя терять при чистке длинной
	// таблицы: без них тело длинного поезда на следующем кадре снова выбирает ветку жребием.
	private void ReapplyActualPredecessors(TrackUnit unit, Dictionary<TrackConnection, TrackConnection> known)
	{
		if (unit == null || known == null || !_actualBody.TryGetValue(unit, out var actualKnown))
		{
			return;
		}
		foreach (var pair in actualKnown)
		{
			if (pair.Key != null && pair.Value != null)
			{
				known[pair.Key] = pair.Value;
			}
		}
	}

	// Таблица машины переполнена — очищается в начале кадра, до засева и тела хоста: раньше
	// очистка срабатывала внутри записи тела хоста, записи у головы пропадали, и на этот кадр
	// игра выбирала ветку стрелки жребием — хвост мелькал на чужой ветке (16 м, прогон ×8)
	private void TrimPredecessors(Vehicle vehicle)
	{
		if (_cameFrom.TryGetValue(vehicle, out var known) && known.Count >= MaxKnownPredecessors)
		{
			known.Clear();
			ReapplyActualPredecessors(vehicle, known);
		}
	}

	// Разворот/телепорт: фактические пары прошлого направления больше не описывают тело.
	// Чистим их до засева, чтобы Дейкстра снова мог засеять новое направление; иначе
	// защита факта держала бы устаревшую ветку до того, как голова пройдёт весь состав.
	private void ClearActualPredecessors(Vehicle vehicle)
	{
		if (vehicle == null)
		{
			return;
		}
		_actualBody.Remove(vehicle);
		_actualOrder.Remove(vehicle);
		if (_cameFrom.TryGetValue(vehicle, out var known))
		{
			known.Clear();
		}
		RemoveHostBodyPairs(vehicle);
	}

	private void ResetActualPredecessorsIfNeeded(Vehicle vehicle, ClientSample a, ClientSample b, bool flipChanged)
	{
		if (flipChanged || SwappedEndsBetween(a, b) || ReversedBetween(a, b) || TeleportedBetween(a, b))
		{
			ClearActualPredecessors(vehicle);
		}
	}

	private void RemoveHostBodyPairs(Vehicle vehicle)
	{
		List<(TrackUnit, TrackConnection)> stale = null;
		foreach (var pair in _hostBody)
		{
			if (pair.Key.Item1 == vehicle)
			{
				stale ??= new List<(TrackUnit, TrackConnection)>();
				stale.Add(pair.Key);
			}
		}
		if (stale != null)
		{
			for (int i = 0; i < stale.Count; i++)
			{
				_hostBody.Remove(stale[i]);
			}
		}
	}

	// Таблицы нет для связи, куда встаёт передняя граница: засеять тем, как машина лежит
	// сейчас (перед → зад), а если передняя граница переезжает (разворот) — путём от нового
	// места к прежнему переднему, тоже вдоль тела. Не нашлось — «неизвестно», чтобы не искать
	// каждый кадр
	private void SeedPredecessors(Vehicle vehicle, TrackConnection conn, float pos)
	{
		try
		{
			if (vehicle == null || conn == null
				|| (_cameFrom.TryGetValue(vehicle, out var seeded) && seeded.ContainsKey(conn)))
			{
				return;
			}
			if (vehicle.IsAttached && vehicle.FrontBound.Connection != null && vehicle.RearBound.Connection != null)
			{
				var front = vehicle.FrontBound;
				var rear = vehicle.RearBound;
				float budget = vehicle.Length + SeedSlackMeters;
				if (front.Connection != conn || Math.Abs(front.Position - pos) > SeedSlackMeters)
				{
					// от нового переднего к прежнему — вдоль тела: записи в направлении нового хода
					NoteChain(vehicle, BuildChain(conn, Mathf.Clamp01(pos), front.Connection, front.Position, budget, out _), forward: false);
				}
				var body = BuildChain(front.Connection, front.Position, rear.Connection, rear.Position, budget, out float length);
				if (IsBodyLength(length, vehicle))
				{
					NoteChain(vehicle, body, forward: false);
				}
			}
			if (!_cameFrom.TryGetValue(vehicle, out var known) || !known.ContainsKey(conn))
			{
				NoteCameFrom(vehicle, conn, conn);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"VehiclePositionStream.SeedPredecessors failed: {ex.Message}");
		}
	}

	// машина въехала на новую связь: прежняя передняя — предшественник новой. Только если она
	// действительно соседняя: после разворота прежняя передняя лежит с другой стороны тела, и
	// такая запись затирала отношение, засеянное при переезде
	private void NoteEnteredConnection(Vehicle vehicle, TrackConnection left, TrackConnection entered)
	{
		if (entered.OuterConnections != null && entered.OuterConnections.Contains(left.InnerConnection))
		{
			if (NoteCameFrom(vehicle, entered, left, actual: true))
			{
				RememberHostBodyPair(vehicle, entered, left);
			}
		}
	}

	/// <summary>Игры выбор предыдущей связи, когда в таблице её не было: он запоминается, чтобы
	/// на следующем кадре тело не перебирало ветки. Настоящее отношение из потока позиций
	/// записывается поверх.</summary>
	public void RememberChosenPredecessor(TrackUnit unit, TrackConnection connection, TrackConnection chosen)
	{
		NoteCameFrom(unit, connection, chosen);
	}

	private static Vector3? CenterOf(Vehicle vehicle)
	{
		var front = vehicle.FrontBound;
		var rear = vehicle.RearBound;
		if (front.Connection == null || rear.Connection == null)
		{
			return null;
		}
		return (front.Connection.Evaluate(front.Position) + rear.Connection.Evaluate(rear.Position)) * 0.5f;
	}

	// Живой прогон: центр машины за кадр ушёл дальше, чем она могла проехать (скорость в
	// реальном времени × время кадра, с запасом), — скачок, если это не разворот. Первой
	// постановки здесь не бывает: шаг считается только от прежнего места машины. Фаза кадра
	// (b == null — машина ехала на экстраполяции) говорит, чем является скачок: догон после
	// экстраполяции или удар о свежий снимок в интерполяции
	// Разворот, случившийся между кадрами отрисовки (в окне задержки): гость экстраполировал к
	// тупику, снимок a уже после разворота — концы машины относительно гостя поменяны местами, и
	// центр законно смещается на ход за окно (замер 20261212-054603: front 54→71.6, rear 69→56.5
	// за кадр). Освобождается только шаг в пределах хода за кадр плюс 3 м: крупный — настоящий
	// скачок отрисовки. Смена ориентации, разворот внутри пары и телепорт (депо) освобождаются
	// целиком отдельно
	private static bool SwapExcused(float step, float speed, TrackPosition frontBefore, TrackPosition rearBefore, ClientSample a)
	{
		return step <= AllowedRenderStep(speed) + 3f
			&& GuestEndsSwapped(frontBefore.Connection, frontBefore.Position, rearBefore.Connection, rearBefore.Position, a);
	}

	private static bool GuestEndsSwapped(TrackConnection frontConn, float frontPos, TrackConnection rearConn, float rearPos, ClientSample a)
	{
		if (frontConn == null || rearConn == null || a?.Tail == null)
		{
			return false;
		}
		var hostFrontConn = ResolveCached(a);
		var hostRearConn = ResolveCached(a.Tail);
		if (hostFrontConn == null || hostRearConn == null)
		{
			return false;
		}
		return SwappedEnds(
			frontConn.Evaluate(Mathf.Clamp01(frontPos)),
			rearConn.Evaluate(Mathf.Clamp01(rearPos)),
			hostFrontConn.Evaluate(Mathf.Clamp01(a.FrontPos)),
			hostRearConn.Evaluate(Mathf.Clamp01(a.Tail.FrontPos)));
	}

	// шаг центра за кадр, который счётчик скачков стенда ещё не считает скачком
	private static float AllowedRenderStep(float speed)
	{
		return speed * Time.unscaledDeltaTime * 2.5f + 2f;
	}

	private void MeasureRenderStep(int vehicleId, float step, float speed, bool turned, string phase)
	{
		if (turned || step <= 2f)
		{
			return;
		}
		float allowed = AllowedRenderStep(speed);
		if (step <= allowed)
		{
			return;
		}
		ClientJumps++;
		if (step > ClientMaxJump)
		{
			float prevMax = ClientMaxJump;
			ClientMaxJump = step;
			// рекордный скачок пишется всегда, в обход лимитера 5 с на машину (LIVETEST_PLAN, пункт 13).
			// Маркер без подстроки «POS JUMP» — список скачков, который собирает verdict.py, не меняется
			MpLog.Info($"JUMP-MAX: vehicle={vehicleId} step={step:0.0}m allowed={allowed:0.0}m speed={speed:0.0}m/s frame={Time.unscaledDeltaTime * 1000.0:0}ms phase={phase} prevMax={prevMax:0.0}m");
		}
		float now = Time.unscaledTime;
		if (_jumpLogAt.TryGetValue(vehicleId, out float loggedAt) && now - loggedAt < 5f)
		{
			return;
		}
		_jumpLogAt[vehicleId] = now;
			MpLog.Info($"POS JUMP: vehicle={vehicleId} step={step:0.0}m allowed={allowed:0.0}m speed={speed:0.0}m/s frame={Time.unscaledDeltaTime * 1000.0:0}ms phase={phase}");
	}

	/// <summary>Дистанция плавного торможения: линейно первые linearSeconds (окно темпа
	/// потока; по умолчанию — константа), дальше экспоненциальный дожим к асимптоте
	/// velocity·(linearSeconds + 1/3). Покрыто PositionStreamTests (П-4).</summary>
	public static float SmoothStopDistance(float velocity, float overSeconds, float linearSeconds = ExtrapolationCapSeconds)
	{
		if (overSeconds <= 0f || velocity <= 0f)
		{
			return 0f;
		}
		if (overSeconds <= linearSeconds)
		{
			return velocity * overSeconds;
		}
		float tail = overSeconds - linearSeconds;
		return velocity * linearSeconds + velocity * (1f - (float)Math.Exp(-3f * tail)) / 3f;
	}
}
