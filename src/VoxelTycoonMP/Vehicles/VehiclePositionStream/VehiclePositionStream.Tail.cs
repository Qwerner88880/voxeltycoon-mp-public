using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;
// Позиции транспорта, клиент: хвост машины по данным хоста. Постановка на путь достраивает тело
// от головы по таблице предшественников, и на стрелке без записи (или с записью прошлого проезда)
// хвост уходил на чужую ветку — центр машины прыгал на 10–25 м.
public partial class VehiclePositionStream
{
	// голова и хвост ближе этого к местам хвоста и головы прошлого снимка — это смена концов
	private const float SwappedEndsMeters = 3f;

	// хвост снимка «до» лежит на пути голова→голова (разворот с выездом, RouteFromRearIfReversed)
	private const float RearOnChainMeters = 1.5f;

	// короче — направление выезда от хвоста не определено, остаётся удержание
	private const float MinRearRouteMeters = 1f;

	private const float BodyLengthSlackMeters = 2.5f;

	private const int MaxHostBodyPairs = 50000;

	private static TrackRefDto RearRefOf(PositionEntry entry)
	{
		if (!entry.HasRear)
		{
			return null;
		}
		return new TrackRefDto
		{
			AssetId = entry.RearAssetId,
			X = entry.RearX,
			Y = entry.RearY,
			Z = entry.RearZ,
			Rotation = entry.RearRotation,
			Shape = entry.RearShape,
			ConnectionIndex = entry.RearConnectionIndex
		};
	}

	// доля длины состава, на которую путь голова → хвост может с ней расходиться: у длинного
	// состава зазоры сцепок копятся, и путь тела 23-вагонного поезда (55 м) выходил на 2.6 м
	// короче — гость не верил пути хоста, и на стрелке хвост ложился на соседнюю ветку
	private const float BodyLengthSlackShare = 0.06f;

	private static bool IsBodyLength(float path, Vehicle vehicle)
	{
		return BodyLengthMatches(path, vehicle.Length);
	}

	/// <summary>На сколько метров сдвинуть голову вперёд, чтобы поделить расхождение длины между
	/// головой и хвостом. Путь короче самого поезда (петля, голова рядом с хвостом) — срезанный угол,
	/// а не длина тела: по нему стоящий поезд уезжал вперёд на 5 м и возвращался. Покрыто PositionStreamTests.</summary>
	public static float LengthShift(float path, float length)
	{
		return path < length && BodyLengthMatches(path, length) ? 5f * (float)Math.Tanh((length - path) / 10f) : 0f;
	}

	/// <summary>Путь голова → хвост соответствует длине машины. Чистая функция — покрыто PositionStreamTests.</summary>
	public static bool BodyLengthMatches(float path, float length)
	{
		return Math.Abs(path - length) <= Math.Max(BodyLengthSlackMeters, length * BodyLengthSlackShare);
	}

	private static ClientSample TailOf(TrackRefDto rear, float position)
	{
		return rear == null ? null : new ClientSample { Front = rear, FrontPos = position };
	}

	// записи пути снимка пишутся поверх таблицы перед каждой постановкой
	private void NoteHostTail(Vehicle vehicle, ClientSample sample)
	{
		try
		{
			var tail = sample.Tail;
			if (tail == null)
			{
				return;
			}
			var front = ResolveCached(sample);
			var rear = ResolveCached(tail);
			if (front == null || rear == null)
			{
				return; // путь ещё не синхронизирован — повторим на следующем кадре
			}
			// путь строится один раз на снимок
			if (tail.ChainTo != sample)
			{
				tail.ChainTo = sample;
				tail.Chain = BuildChain(front, Mathf.Clamp01(sample.FrontPos), rear, Mathf.Clamp01(tail.FrontPos),
					vehicle.Length + SeedSlackMeters, out tail.ChainTotal);
			}
			// длинный состав изгибается: кратчайший путь голова → хвост тогда срезает угол и короче
			// самой машины. Такому пути не верим — хвост ляжет по тому, как машина ехала
			if (!IsBodyLength(tail.ChainTotal, vehicle))
			{
				MpLog.Dbg($"HOST-BODY rejected: vehicle={vehicle.Id} chain={tail.ChainTotal:0.0} len={vehicle.Length:0.0}");
				return;
			}
			TrustHostBody(vehicle, front, tail.Chain);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"VehiclePositionStream.NoteHostTail failed: {ex.Message}");
		}
	}

	public int ClientTailChecks { get; private set; }

	public int ClientTailBad { get; private set; }

	public float ClientTailWorst { get; private set; }

	private const float TailBadMeters = 3f;

	// порог, после которого тело переставляется по цепочке хоста: 3–4 м ещё дают
	// ошибку на кривой, а 14–73 м — это уже хвост на другой ветке и скачок центра
	private const float TailFixMeters = 6f;

	private bool _tailFixSkipFlip;

	private float _tailLogAt;

	private long _headChecks;

	public long ClientHeadBad { get; private set; }

	public float ClientHeadWorst { get; private set; }

	private double _headErrorSum;

	private float _headLogAt;

	public float ClientHeadMean => _headChecks > 0 ? (float)(_headErrorSum / _headChecks) : 0f;

	// Голова гостя против головы снимка хоста: сдвиг постановки (длина тела на
	// кривых) виден здесь, а не только по хвосту. Порог — как у хвоста (3 м).
	private void MeasureHead(Vehicle vehicle, ClientSample sample)
	{
		var hostFront = ResolveCached(sample);
		if (hostFront == null || vehicle.FrontBound.Connection == null)
		{
			return;
		}
		float error = (vehicle.FrontBound.Connection.Evaluate(Mathf.Clamp01(vehicle.FrontBound.Position))
			- hostFront.Evaluate(Mathf.Clamp01(sample.FrontPos))).magnitude;
		_headChecks++;
		_headErrorSum += error;
		if (error <= TailBadMeters)
		{
			return;
		}
		ClientHeadBad++;
		ClientHeadWorst = Math.Max(ClientHeadWorst, error);
		if (Time.unscaledTime - _headLogAt >= 1f)
		{
			_headLogAt = Time.unscaledTime;
			MpLog.Info($"HEAD OFF: vehicle={vehicle.Id} error={error:0.0}m len={vehicle.Length:0.0} guestFront={vehicle.FrontBound.Connection.Evaluate(Mathf.Clamp01(vehicle.FrontBound.Position))} hostFront={hostFront.Evaluate(Mathf.Clamp01(sample.FrontPos))}");
		}
	}

	// стенд: счётчик скачков смотрит на середину машины и не видит вагонов на чужой ветке.
	// Хвост гостя сравнивается с хвостом хоста; сдвиг головы (интерполяция) вычитается
	private void MeasureTail(Vehicle vehicle, ClientSample sample, TrackConnection frontConn, float frontPos)
	{
		var tail = sample.Tail;
		var rearConn = tail == null ? null : ResolveCached(tail);
		var hostFront = ResolveCached(sample);
		if (rearConn == null || hostFront == null || frontConn == null || vehicle.RearBound.Connection == null)
		{
			return;
		}
		var rear = vehicle.RearBound;
		Vector3 guestRear = rear.Connection.Evaluate(Mathf.Clamp01(rear.Position));
		float lead = (frontConn.Evaluate(Mathf.Clamp01(frontPos)) - hostFront.Evaluate(Mathf.Clamp01(sample.FrontPos))).magnitude;
		float error = (guestRear - rearConn.Evaluate(Mathf.Clamp01(tail.FrontPos))).magnitude - lead;
		ClientTailChecks++;
		if (error <= TailBadMeters)
		{
			return;
		}
		ClientTailBad++;
		ClientTailWorst = Math.Max(ClientTailWorst, error);
		if (Time.unscaledTime - _tailLogAt >= 1f)
		{
			_tailLogAt = Time.unscaledTime;
			MpLog.Info($"TAIL OFF: vehicle={vehicle.Id} error={error:0.0}m len={vehicle.Length:0.0} units={vehicle.Units.Count} guestRear={guestRear} hostRear={rearConn.Evaluate(Mathf.Clamp01(tail.FrontPos))} lead={lead:0.0} v={sample.Velocity:0.0} chain={tail.ChainTotal:0.0}");
		}
	}

	// пары, взятые из тела машины на хосте: им верим и там, где соседство путей не подтверждается
	// (на стрелке тело ложится с изломом, и без этого игра выбирала ветку жребием)
	private readonly Dictionary<(TrackUnit, TrackConnection), TrackConnection> _hostBody = new();

	private void RememberHostBodyPair(TrackUnit unit, TrackConnection connection, TrackConnection previous)
	{
		if (unit == null || connection == null || previous == null)
		{
			return;
		}
		if (_hostBody.Count > MaxHostBodyPairs)
		{
			_hostBody.Clear(); // проданные машины и снесённые пути: следующий кадр наполнит заново
		}
		_hostBody[(unit, connection)] = previous;
	}

	// head — кусок, на котором у хоста голова: путь может начинаться уже со следующего, если голова
	// стоит в самом начале куска
	// force — применить цепочку хоста поверх фактических пар; нужен только коррекции хвоста,
	// когда обычная постановка уже дала тело на чужой ветке.
	private void TrustHostBody(Vehicle vehicle, TrackConnection head, List<ChainHop> chain, bool force = false)
	{
		if (chain == null)
		{
			return;
		}
		TrackConnection nearer = head;
		for (int i = 0; i < chain.Count; i++)
		{
			ChainHop hop = chain[i];
			// касание куска в одной точке — след поиска пути, а не часть тела
			if (Mathf.Approximately(hop.EntryPos, hop.ExitPos))
			{
				continue;
			}
			TrackConnection travel = TravelConnection(hop, forward: false);
			// тот же кусок задом наперёд — не предшественник: игра прицепила бы кузов вперёд кабины
			if (travel == nearer || travel == nearer.InnerConnection)
			{
				continue;
			}
			// Уже увиденная в движении пара сильнее цепочки Дейкстры. Если цепочка ей
			// противоречит — на развязке она выбрала другую ветку той же длины; остаток
			// цепочки тоже недостоверен, дальше её не применяем. Фактические пары тела
			// уже лежат в таблице и не дадут телу уйти на чужую ветку.
			if (!force
				&& _actualBody.TryGetValue(vehicle, out var actualKnown)
				&& actualKnown.TryGetValue(nearer, out var actualPrevious)
				&& actualPrevious != null)
			{
				if (!ReferenceEquals(actualPrevious, travel))
				{
					break;
				}
				nearer = travel;
				continue;
			}
			if (NoteCameFrom(vehicle, nearer, travel, actual: force))
			{
				RememberHostBodyPair(vehicle, nearer, travel);
			}
			nearer = travel;
		}
	}

	// Если после обычной постановки хвост всё ещё на чужой ветке (ошибка больше 6 м), тело
	// переставляется по цепочке хоста в том же кадре, до отрисовки — рывок центра не показывается.
	private void CorrectTailIfNeeded(Vehicle vehicle, ClientSample sample, ClientSample next, TrackConnection frontConn, float frontPos)
	{
		if (sample?.Tail?.Chain == null || !IsBodyLength(sample.Tail.ChainTotal, vehicle))
		{
			return;
		}
		if (_tailFixSkipFlip || ReversedBetween(sample, next) || SwappedEndsBetween(sample, next) || TeleportedBetween(sample, next))
		{
			return;
		}
		var hostFront = ResolveCached(sample);
		var hostRear = ResolveCached(sample.Tail);
		var rear = vehicle.RearBound;
		if (hostFront == null || hostRear == null || rear.Connection == null || frontConn == null)
		{
			return;
		}
		float error = TailErrorMeters(vehicle, frontConn, frontPos, sample);
		if (error <= TailFixMeters)
		{
			return;
		}
		TrustHostBody(vehicle, hostFront, sample.Tail.Chain, force: true);
		TrackUnitPaths.PlaceAttached(vehicle, new TrackPosition(frontConn, Mathf.Clamp01(frontPos)));
		MpLog.Dbg($"TAIL-FIX: vehicle={vehicle.Id} error={error:0.0}m");
		if (TailErrorMeters(vehicle, frontConn, frontPos, sample) > TailFixMeters)
		{
			// Цепочка хоста принята, но тело всё равно не село: голова гостя ушла на
			// соседнюю ветку стрелки. Ставим её на проверенную точку хоста — иначе
			// хвост остаётся на другой ветке и центр прыгает на десятки метров.
			TrackUnitPaths.PlaceAttached(vehicle, new TrackPosition(hostFront, Mathf.Clamp01(sample.FrontPos)));
			MpLog.Dbg($"TAIL-SNAP: vehicle={vehicle.Id}");
		}
	}

	private float TailErrorMeters(Vehicle vehicle, TrackConnection frontConn, float frontPos, ClientSample sample)
	{
		if (vehicle == null)
		{
			return 0f;
		}
		var hostFront = ResolveCached(sample);
		var hostRear = sample?.Tail == null ? null : ResolveCached(sample.Tail);
		var rear = vehicle.RearBound;
		if (hostFront == null || hostRear == null || rear.Connection == null || frontConn == null)
		{
			return 0f;
		}
		float lead = (frontConn.Evaluate(Mathf.Clamp01(frontPos)) - hostFront.Evaluate(Mathf.Clamp01(sample.FrontPos))).magnitude;
		return (rear.Connection.Evaluate(Mathf.Clamp01(rear.Position)) - hostRear.Evaluate(Mathf.Clamp01(sample.Tail.FrontPos))).magnitude - lead;
	}

	private bool IsHostBodyPair(TrackUnit unit, TrackConnection connection, TrackConnection previous)
	{
		return _hostBody.TryGetValue((unit, connection), out var trusted) && trusted == previous;
	}

	// Тупик: хост меняет голову с хвостом, Flipped состава при этом не меняется, а путь «голова →
	// голова» короче порога перемещения — гость вёл бы поезд задом на всю его длину
	private static bool SwappedEndsBetween(ClientSample a, ClientSample b)
	{
		if (a == null || b == null)
		{
			return false;
		}
		var frontA = ResolveCached(a);
		var frontB = ResolveCached(b);
		var rearA = a.Tail == null ? null : ResolveCached(a.Tail);
		var rearB = b.Tail == null ? null : ResolveCached(b.Tail);
		if (frontA == null || frontB == null || rearA == null || rearB == null)
		{
			return false;
		}
		return SwappedEnds(frontA.Evaluate(a.FrontPos), rearA.Evaluate(a.Tail.FrontPos),
			frontB.Evaluate(b.FrontPos), rearB.Evaluate(b.Tail.FrontPos));
	}

	/// <summary>Концы машины поменялись местами. Чистая функция — покрыто PositionStreamTests.</summary>
	public static bool SwappedEnds(Vector3 frontA, Vector3 rearA, Vector3 frontB, Vector3 rearB)
	{
		return (frontB - rearA).magnitude < SwappedEndsMeters
			&& (rearB - frontA).magnitude < SwappedEndsMeters
			&& (frontB - frontA).magnitude > SwappedEndsMeters * 2f;
	}
}
