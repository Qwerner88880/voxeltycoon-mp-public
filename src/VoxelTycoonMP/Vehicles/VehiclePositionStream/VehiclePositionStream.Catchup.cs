using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP;
// Позиции транспорта, клиент: догон вместо рывка. Цель кадра (интерполяция между снимками) иногда
// отходит от того, где машина стоит у гостя, на метры и десятки метров: первые снимки после
// подключения (мир гостя отстаёт от хоста на время передачи), возврат в зону интереса после
// редких снимков, экстраполяция, ушедшая дальше хоста. Раньше машина ставилась в цель сразу и
// перескакивала. Теперь она догоняет цель по рельсам/дороге с ускорением, а если оказалась
// впереди — ждёт, пока цель подойдёт.
public partial class VehiclePositionStream
{
	// дальше — не догон, а перемещение (депо, снос пути): ставим сразу
	private const float CatchupMaxMeters = 500f;

	// скорость догона — во столько раз быстрее самой машины (счётчик скачков стенда терпит 2.5×)
	private const float CatchupSpeedFactor = 2f;

	// стоящую цель догоняем не медленнее этого, м/с
	private const float CatchupMinSpeed = 30f;

	// сверх хода машины догон за один кадр сдвигает её не дальше этого
	private const float CatchupMaxFrameStepMeters = 1.5f;

	// разрыв не больше обычного шага кадра плюс этот запас — догон не нужен
	private const float CatchupEngageSlackMeters = 1f;

	// машина впереди цели ждёт её не дольше этого; дальше — ставим в цель
	private const float CatchupAheadHoldSeconds = 1.5f;

	// с какого момента машина ждёт отставшую цель
	private readonly Dictionary<int, float> _aheadHoldSince = new();

	public long ClientCatchups;

	public long ClientAheadHolds;

	// хост развернулся незаметно для гостя: догон начат от хвоста
	public long ClientTurnedCatchups;

	/// <summary>Цель кадра (conn, pos) заменяется ближайшей к машине точкой на пути к ней, если
	/// машина за кадр иначе прыгнула бы. Перемещения (разворот, смена концов, депо, далёкая
	/// цель, нет пути) остаются мгновенными.</summary>
	private void SmoothTowardsTarget(Vehicle vehicle, ClientSample a, ClientSample b, ref TrackConnection conn, ref float pos)
	{
		var current = vehicle.FrontBound;
		var currentConn = current.Connection;
		if (!vehicle.IsAttached || currentConn == null || conn == null || vehicle.Flipped != a.Flipped
			|| ReversedBetween(a, b) || TeleportedBetween(a, b) || SwappedEndsBetween(a, b))
		{
			_aheadHoldSince.Remove(vehicle.Id);
			return;
		}
		float currentPos = Mathf.Clamp01(current.Position);
		Vector3 target = conn.Evaluate(Mathf.Clamp01(pos));
		float gap = (target - currentConn.Evaluate(currentPos)).magnitude;
		float speed = (b?.Velocity ?? a.Velocity) * Math.Max(0, (int)a.GameSpeed);
		float frame = Time.unscaledDeltaTime;
		if (gap <= speed * frame * CatchupSpeedFactor + CatchupEngageSlackMeters || gap > CatchupMaxMeters
			|| IsReversalTarget(vehicle, a, b, target, speed * frame * CatchupSpeedFactor))
		{
			_aheadHoldSince.Remove(vehicle.Id);
			return;
		}
		var chain = BuildChain(currentConn, currentPos, conn, Mathf.Clamp01(pos), gap * 1.5f + 10f, out float total);
		if (chain == null || chain.Count == 0 || total <= 0.0001f)
		{
			_aheadHoldSince.Remove(vehicle.Id);
			return;
		}
		if (!LeadsForward(chain[0]))
		{
			if (a.GameSpeed == 0)
			{
				_aheadHoldSince[vehicle.Id] = Time.unscaledTime;
			}
			FollowTargetBehind(vehicle, TurnedAway(vehicle, a, total), CatchupStep(speed, frame), ref conn, ref pos);
			return;
		}
		_aheadHoldSince.Remove(vehicle.Id);
		float step = CatchupStep(speed, frame);
		if (step >= total)
		{
			return;
		}
		var walk = new ClientSample { Chain = chain, ChainTotal = total };
		PackChain(walk);
		if (WalkChain(chain, walk.ChainEntries, walk.ChainExits, walk.ChainLengths, step, out var stepConn, out float stepPos))
		{
			conn = stepConn;
			pos = stepPos;
			ClientCatchups++;
		}
	}

	// путь к цели ведёт назад: либо хост развернулся, либо гость уехал вперёд
	private void FollowTargetBehind(Vehicle vehicle, bool turned, float step, ref TrackConnection conn, ref float pos)
	{
		if (turned)
		{
			_aheadHoldSince.Remove(vehicle.Id);
			ClientTurnedCatchups++;
			FollowFromRear(vehicle.RearBound, step, ref conn, ref pos);
			return;
		}
		var front = vehicle.FrontBound;
		float frontPos = Mathf.Clamp01(front.Position);
		if (!HoldWhileAhead(vehicle.Id, front.Connection, frontPos, ref conn, ref pos))
		{
			RewindTowards(front.Connection, frontPos, step, ref conn, ref pos);
		}
	}

	// Хост развернулся и уехал, а гость разворота не увидел (снимки рядом с ним не дошли): цель позади,
	// и хвост хоста к голове гостя ближе его головы. Это не «гость уехал вперёд»: ждать нечего, а откат
	// вёл поезд хвостом вперёд — у переезда ещё и без предупреждения, шлагбаум закрывался под поездом
	private static bool TurnedAway(Vehicle vehicle, ClientSample a, float toTarget)
	{
		var hostRear = a.Tail == null ? null : ResolveCached(a.Tail);
		var front = vehicle.FrontBound;
		if (hostRear == null || vehicle.RearBound.Connection == null)
		{
			return false;
		}
		var toRear = BuildChain(front.Connection, Mathf.Clamp01(front.Position), hostRear, a.Tail.FrontPos, toTarget, out float total);
		return toRear != null && !LeadsForward(toRear[0]) && TrackUnitPaths.HostFacesAway(toTarget, total, vehicle.Length);
	}

	// разворот на месте, как у игры (TrackUnit.FlipImmediately): голова встаёт на место хвоста, тело
	// остаётся где было, — и отсюда обычный догон
	private static void FollowFromRear(TrackPosition rear, float step, ref TrackConnection conn, ref float pos)
	{
		var turned = rear.Connection.InnerConnection;
		float turnedPos = Mathf.Clamp01(1f - rear.Position);
		float gap = (conn.Evaluate(Mathf.Clamp01(pos)) - turned.Evaluate(turnedPos)).magnitude;
		var chain = BuildChain(turned, turnedPos, conn, Mathf.Clamp01(pos), gap * 1.5f + 10f, out float total);
		if (chain != null && chain.Count > 0 && LeadsForward(chain[0]))
		{
			if (step >= total)
			{
				return;
			}
			var walk = new ClientSample { Chain = chain, ChainTotal = total };
			PackChain(walk);
			if (WalkChain(chain, walk.ChainEntries, walk.ChainExits, walk.ChainLengths, step, out var stepConn, out float stepPos))
			{
				conn = stepConn;
				pos = stepPos;
				return;
			}
		}
		conn = turned;
		pos = turnedPos;
	}

	// долгий кадр (подвисание игры) не превращает догон в рывок: шаг не больше удвоенного хода
	// машины за кадр плюс CatchupMaxFrameStepMeters
	private static float CatchupStep(float speed, float frame)
	{
		return Math.Min(Math.Max(speed * CatchupSpeedFactor, CatchupMinSpeed) * frame,
			speed * frame * CatchupSpeedFactor + CatchupMaxFrameStepMeters);
	}

	// ожидание впереди цели вышло — машина откатывается к цели по пути шагом догона, а не
	// переставляется рывком. Путь считается от цели к машине (по ходу): шаг по пути от машины
	// назад ставил голову на связь задом наперёд, и тело ложилось по другую сторону головы —
	// хвост уезжал на 45 м у стоящего поезда
	private static void RewindTowards(TrackConnection currentConn, float currentPos, float step, ref TrackConnection conn, ref float pos)
	{
		float gap = (conn.Evaluate(Mathf.Clamp01(pos)) - currentConn.Evaluate(currentPos)).magnitude;
		var chain = BuildChain(conn, Mathf.Clamp01(pos), currentConn, currentPos, gap * 1.5f + 10f, out float total);
		if (chain == null || chain.Count == 0 || step >= total)
		{
			return;
		}
		var rewind = new ClientSample { Chain = chain, ChainTotal = total };
		PackChain(rewind);
		if (WalkChain(chain, rewind.ChainEntries, rewind.ChainExits, rewind.ChainLengths, total - step, out var backConn, out float backPos))
		{
			conn = backConn;
			pos = backPos;
		}
	}

	// машина впереди цели (экстраполяция ушла дальше хоста): стоит и ждёт; назад не едет
	// На паузе (вход игрока: хост стоит, пока передаёт мир) цель не двигается, и время ожидания
	// не засчитывается — иначе после паузы все машины, уехавшие вперёд, разом откатывались бы.
	// false — ожидание вышло
	private bool HoldWhileAhead(int vehicleId, TrackConnection currentConn, float currentPos, ref TrackConnection conn, ref float pos)
	{
		float now = Time.unscaledTime;
		if (!_aheadHoldSince.TryGetValue(vehicleId, out float since))
		{
			since = now;
			_aheadHoldSince[vehicleId] = now;
		}
		if (now - since >= CatchupAheadHoldSeconds)
		{
			return false;
		}
		conn = currentConn;
		pos = currentPos;
		ClientAheadHolds++;
		return true;
	}

	// Цель у хвоста — настоящая смена концов: тело то же, ставим сразу. Одна лишь
	// близость хвоста хоста к голове гостя этого не доказывает: на выезде из депо
	// голова гостя стоит у места выезда, а хвост только что уехавшего хоста рядом —
	// TargetAtRear срабатывал ложно, догон отключался, и машина ставилась рывком
	// на накопленное отставание. Требуем фактический обмен концов относительно
	// гостя (GuestEndsSwapped) — как в освобождении счётчика.
	private static bool IsReversalTarget(Vehicle vehicle, ClientSample a, ClientSample b, Vector3 target, float frameTravel)
	{
		return TargetAtRear(vehicle, a, b, target, frameTravel)
			&& GuestEndsSwapped(vehicle.FrontBound.Connection, vehicle.FrontBound.Position, vehicle.RearBound.Connection, vehicle.RearBound.Position, a);
	}

	// цель у хвоста машины — смена концов (разворот): тело то же, ставим сразу. Разворот — только
	// если и хвост хоста у головы гостя: после паузы входа игрока гость уезжает вперёд на длину
	// поезда, цель тогда тоже у его хвоста, но хвост хоста далеко позади — это догон, не разворот
	private static bool TargetAtRear(Vehicle vehicle, ClientSample a, ClientSample b, Vector3 target, float frameTravel)
	{
		var rear = vehicle.RearBound;
		var front = vehicle.FrontBound;
		if (rear.Connection == null || front.Connection == null
			|| (rear.Connection.Evaluate(Mathf.Clamp01(rear.Position)) - target).magnitude >= SwappedEndsMeters + frameTravel)
		{
			return false;
		}
		var hostRear = (b ?? a).Tail;
		var hostRearConn = hostRear == null ? null : ResolveCached(hostRear);
		if (hostRearConn == null)
		{
			return true; // хвоста в снимке нет — прежнее правило
		}
		Vector3 guestFront = front.Connection.Evaluate(Mathf.Clamp01(front.Position));
		return (hostRearConn.Evaluate(Mathf.Clamp01(hostRear.FrontPos)) - guestFront).magnitude < SwappedEndsMeters * 2f + frameTravel;
	}

	/// <summary>Путь к цели начинается вперёд по связи машины. Первый шаг цепочки — связь самой
	/// машины; нулевой шаг (машина на краю связи) уходит через тот конец, у которого стоит.
	/// Чистая функция — покрыто PositionStreamTests.</summary>
	public static bool LeadsForward(float entryPos, float exitPos)
	{
		if (Math.Abs(exitPos - entryPos) > 0.0001f)
		{
			return exitPos > entryPos;
		}
		return exitPos >= 0.5f;
	}

	private static bool LeadsForward(ChainHop first)
	{
		return LeadsForward(first.EntryPos, first.ExitPos);
	}
}
