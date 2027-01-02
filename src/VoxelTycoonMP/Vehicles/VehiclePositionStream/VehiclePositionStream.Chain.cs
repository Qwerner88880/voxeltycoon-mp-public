using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;
// Позиции транспорта, клиент: движение вдоль цепочки соединённых путей между двумя снимками.
public partial class VehiclePositionStream
{
	public static int DirectionSign(ClientSample prev, ClientSample a)
	{
		// второго снимка нет, пока машина едет по догадке: направление по паре не определить
		if (prev == null || a == null)
		{
			return 0;
		}
		try
		{
			if (SameConnection(prev.Front, a.Front))
			{
				float delta = a.FrontPos - prev.FrontPos;
				return delta > 0.0005f ? 1 : ((delta < -0.0005f) ? (-1) : 0);
			}
			return 0;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("VehiclePositionStream.DirectionSign", swallowed);
			return 0;
		}
	}

	// Направление вдоль связи, когда по двум снимкам его не видно (машина только тронулась
	// или переехала на другую связь): от хвоста к голове по границам самой машины.
	// transform.forward для этого не годился — transform корня игра не поворачивает (это всегда
	// +Z мира), и на путях, идущих в −Z, машина между пакетами ехала назад
	private static int TransformDirectionSign(Vehicle vehicle, TrackConnection conn)
	{
		try
		{
			var direction = conn.Evaluate(1f) - conn.Evaluate(0f);
			TrackPosition front = vehicle.FrontBound;
			TrackPosition rear = vehicle.RearBound;
			if (front.Connection == null || rear.Connection == null)
			{
				return 1;
			}
			var pointing = front.Connection.Evaluate(front.Position) - rear.Connection.Evaluate(rear.Position);
			return Vector3.Dot(pointing, direction) >= 0f ? 1 : (-1);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("VehiclePositionStream.TransformDirectionSign", swallowed);
			return 1;
		}
	}

	private static bool SameConnection(TrackRefDto x, TrackRefDto y)
	{
		if (x == null || y == null)
		{
			return false;
		}
		if (x.AssetId == y.AssetId && x.X == y.X && x.Y == y.Y && x.Z == y.Z && x.Rotation == y.Rotation)
		{
			return x.ConnectionIndex == y.ConnectionIndex;
		}
		return false;
	}

	// Машина развернулась между двумя снимками: голова после разворота — прежний хвост.
	// Движение головы «до → после» — путь назад вдоль собственного состава на его длину, и
	// поезд отъезжал назад, чтобы затем мгновенно встать на место. До смены основания машина
	// стоит там, где была на снимке до разворота; новое основание разворачивает её на месте
	public static bool ReversedBetween(ClientSample a, ClientSample b)
	{
		return a != null && b != null && a.Flipped != b.Flipped;
	}

	// Разворот в тупике и сразу выезд: голова «после» стоит за прежним хвостом, а путь
	// голова→голова идёт сквозь собственный состав. Flipped при этом не меняется, концы
	// снимков не совпадают (поезд успел отъехать), и гость протаскивал поезд через себя —
	// скачок на 7–10 м при смене основания. Новая голова —
	// прежний хвост: ведём её от хвоста снимка «до» к голове снимка «после»
	private static void RouteFromRearIfReversed(ClientSample a, TrackConnection connB, ClientSample b)
	{
		var rearConn = a.Tail == null ? null : ResolveCached(a.Tail);
		if (rearConn == null || a.Chain == null || !ChainPassesNear(a.Chain, rearConn.Evaluate(a.Tail.FrontPos)))
		{
			return;
		}
		var fromRear = BuildChain(rearConn, a.Tail.FrontPos, connB, b.FrontPos, ChainSearchMeters(a, b), out float total);
		if (fromRear == null || total < MinRearRouteMeters)
		{
			return;
		}
		a.Chain = fromRear;
		a.ChainTotal = total;
	}

	private static bool ChainPassesNear(List<ChainHop> chain, Vector3 point)
	{
		foreach (var hop in chain)
		{
			if ((hop.Conn.Evaluate(hop.EntryPos) - point).sqrMagnitude < RearOnChainMeters * RearOnChainMeters
				|| (hop.Conn.Evaluate(hop.ExitPos) - point).sqrMagnitude < RearOnChainMeters * RearOnChainMeters
				|| (hop.Conn.Evaluate((hop.EntryPos + hop.ExitPos) * 0.5f) - point).sqrMagnitude < RearOnChainMeters * RearOnChainMeters)
			{
				return true;
			}
		}
		return false;
	}

	private static bool InterpolateAlongChain(ClientSample a, TrackConnection connA,
		ClientSample b, float k, bool hold, out TrackConnection conn, out float pos)
	{
		if (hold)
		{
			conn = connA;
			pos = a.FrontPos;
			return true;
		}
		var connection = ResolveCached(b);
		if (connection == null)
		{
			// связь следующего снимка ещё не синхронизирована: FrontPos снимков измерены на
			// разных связях, лерпить их нельзя — держим базу (резолв повторится в новом кадре)
			conn = connA;
			pos = a.FrontPos;
			return true;
		}
		if (connection == connA)
		{
			conn = connA;
			pos = Mathf.Lerp(a.FrontPos, b.FrontPos, k);
			return true;
		}
		// цепочка между одной и той же парой снимков не меняется: раньше она строилась заново каждый кадр
		if (a.ChainTo != b || !ChainStillBuilt(a.Chain))
		{
			a.ChainTo = b;
			a.Chain = BuildChain(connA, a.FrontPos, connection, b.FrontPos, ChainSearchMeters(a, b), out a.ChainTotal);
			RouteFromRearIfReversed(a, connection, b);
			PackChain(a);
		}
		if (a.Chain == null || a.ChainTotal <= 0.0001f)
		{
			conn = connA;
			pos = a.FrontPos;
			return false;
		}
		return WalkChain(a.Chain, a.ChainEntries, a.ChainExits, a.ChainLengths,
			Mathf.Clamp01(k) * a.ChainTotal, out conn, out pos);
	}

	/// <summary>Расстояние между снимками больше того, что машина могла проехать за интервал
	/// (с запасом): не движение, а перемещение. Чистая функция — покрыто PositionStreamTests.</summary>
	public static bool BeyondReach(float distance, float reach)
	{
		return distance > reach * 2f + TeleportSlackMeters;
	}

	/// <summary>Между двумя снимками машина переместилась, а не проехала: разворот на тупике
	/// (передняя граница встаёт на место задней — при повороте состава Flipped не меняется),
	/// выезд из депо. База старше FullRefreshSeconds — не пара: это выход в зону обзора.</summary>
	private static bool TeleportedBetween(ClientSample a, ClientSample b)
	{
		if (a == null || b == null)
		{
			return false;
		}
		float span = b.CaptureTime - a.CaptureTime;
		if (span <= 0f || span > FullRefreshSeconds)
		{
			return false;
		}
		var connA = ResolveCached(a);
		var connB = ResolveCached(b);
		if (connA == null || connB == null)
		{
			return false;
		}
		float distance = (connB.Evaluate(b.FrontPos) - connA.Evaluate(a.FrontPos)).magnitude;
		float speed = Math.Max(Math.Max(0, (int)a.GameSpeed), Math.Max(0, (int)b.GameSpeed));
		return BeyondReach(distance, Math.Max(a.Velocity, b.Velocity) * speed * span);
	}

	/// <summary>Сколько метров искать путь между двумя снимками: путь, который машина реально могла проехать
	/// за время между ними (скорость × скорость игры × время), с запасом. Прежний жёсткий лимит 60 м на ×8
	/// не покрывал и одного интервала быстрого поезда — путь не находился, машина прыгала (плейтест 15.10).</summary>
	private static float ChainSearchMeters(ClientSample a, ClientSample b)
	{
		float span = Math.Max(0f, b.CaptureTime - a.CaptureTime);
		float velocity = Math.Max(a.Velocity, b.Velocity);
		float speed = Math.Max(1, Math.Max((int)a.GameSpeed, (int)b.GameSpeed));
		return Mathf.Clamp(velocity * speed * span * 1.5f + 20f, MaxChainMeters, MaxChainSearchMeters);
	}

	public static List<ChainHop> BuildChain(TrackConnection connA, float posA, TrackConnection connB, float posB, out float total)
	{
		return BuildChain(connA, posA, connB, posB, MaxChainMeters, out total);
	}

	/// <summary>Кратчайший путь по рельсам/дорогам от (connA, posA) до (connB, posB), не длиннее maxMeters.
	/// Раньше был перебор в глубину с возвратом: он брал ПЕРВЫЙ найденный путь (и начинал «назад»), поэтому при
	/// большом лимите находил объезд через петлю, а на развязках число вариантов росло экспоненциально.
	/// Теперь — поиск по возрастанию пройденного расстояния (Дейкстра) с ограничением числа узлов.</summary>
	public static List<ChainHop> BuildChain(TrackConnection connA, float posA, TrackConnection connB, float posB, float maxMeters,
		out float total)
	{
		total = 0f;
		try
		{
			// путь ищется на каждый снимок каждой машины: списки берём из запаса игры, а не создаём заново
			using var nodes = PooledList<ChainNode>.Take();
			using var open = PooledList<int>.Take();
			using var candidates = PooledList<TrackConnection>.Take();
			using var sides = PooledList<float>.Take();
			using var settled = PooledHashSet<(TrackConnection, bool)>.Take();
			nodes.Add(new ChainNode { Conn = connA, EntryPos = posA, Dist = 0f, Parent = -1 });
			open.Add(0);
			var goalStart = connB.Evaluate(0f);
			var goalEnd = connB.Evaluate(1f);
			while (open.Count > 0 && nodes.Count < MaxChainNodes)
			{
				int bestSlot = 0;
				for (int i = 1; i < open.Count; i++)
				{
					if (nodes[open[i]].Dist < nodes[open[bestSlot]].Dist)
					{
						bestSlot = i;
					}
				}
				int index = open[bestSlot];
				open.RemoveAt(bestSlot);
				var node = nodes[index];
				if (node.IsGoal)
				{
					total = node.Dist;
					return Reconstruct(nodes, index, posB);
				}
				if (index != 0 && !settled.Add((node.Conn, node.EntryPos >= 0.5f)))
				{
					continue;
				}
				float length = Math.Max(0.0001f, node.Conn.Length);
				// цель на том же куске — прямо по нему. Раньше путь выезжал за ближний край и возвращался: машина
				// у начала куска принимала цель впереди за цель позади и стояла до полутора секунд
				if ((index != 0 || connA == connB) && TryGoalNode(node, index, connB, posB, out var goal))
				{
					nodes.Add(goal);
					open.Add(nodes.Count - 1);
					continue;
				}
				for (int end = 0; end <= 1; end++)
				{
					float atEnd = node.Dist + Math.Abs(end - node.EntryPos) * length;
					if (atEnd > maxMeters)
					{
						continue;
					}
					var point = node.Conn.Evaluate(end);
					// по прямой до цели дальше, чем осталось метров: любой путь отсюда ещё длиннее (запас — на щели между кусками)
					float straight = Math.Min((point - goalStart).magnitude, (point - goalEnd).magnitude);
					if (atEnd + straight * 0.9f - 1f > maxMeters)
					{
						continue;
					}
					CollectNext(node.Conn, point, candidates, sides);
					for (int i = 0; i < candidates.Count; i++)
					{
						var next = candidates[i];
						// сюда с этого конца уже доехали короче
						if (settled.Contains((next, sides[i] >= 0.5f)))
						{
							continue;
						}
						nodes.Add(new ChainNode
						{
							Conn = next,
							EntryPos = sides[i],
							Dist = atEnd,
							Parent = index,
							ParentExit = end
						});
						open.Add(nodes.Count - 1);
					}
				}
			}
			return null;
		}
		catch (Exception swallowed)
		{
			// цепочка позиций не собрана — вернём null, поток позиций продолжит со следующего кадра
			MpLog.Swallowed("VehiclePositionStream.BuildChain", swallowed);
			return null;
		}
	}

	// цель узнаётся с любой стороны: иначе путь проходил мимо и возвращался разворотом
	private static bool TryGoalNode(ChainNode node, int index, TrackConnection connB, float posB,
		out ChainNode goal)
	{
		goal = default;
		float length = Math.Max(0.0001f, node.Conn.Length);
		bool fromOtherSide = node.Conn == connB.InnerConnection;
		if (node.Conn != connB && !fromOtherSide)
		{
			return false;
		}
		float entry = fromOtherSide ? 1f - node.EntryPos : node.EntryPos;
		goal = new ChainNode
		{
			Conn = connB,
			EntryPos = entry,
			Dist = node.Dist + Math.Abs(posB - entry) * length,
			Parent = index,
			IsGoal = true
		};
		return true;
	}

	// путь из кэша мог потерять кусок (снос между двумя снимками) — тогда строим заново
	private static bool ChainStillBuilt(List<ChainHop> chain)
	{
		if (chain == null)
		{
			return true;
		}
		for (int i = 0; i < chain.Count; i++)
		{
			var track = chain[i].Conn?.Track;
			if (track == null || !track.IsBuilt)
			{
				return false;
			}
		}
		return true;
	}

	private static List<ChainHop> Reconstruct(List<ChainNode> nodes, int goalIndex, float targetPos)
	{
		var chain = new List<ChainHop>(8);
		var goal = nodes[goalIndex];
		chain.Add(new ChainHop { Conn = goal.Conn, EntryPos = goal.EntryPos, ExitPos = targetPos });
		// узел-цель и узел connB совпадают по рельсу: начинаем от родителя узла connB
		var child = nodes[goal.Parent];
		while (child.Parent >= 0)
		{
			var parent = nodes[child.Parent];
			chain.Add(new ChainHop { Conn = parent.Conn, EntryPos = parent.EntryPos, ExitPos = child.ParentExit });
			child = parent;
		}
		chain.Reverse();
		return chain;
	}

	// куда можно ехать дальше из точки exitPoint и каким концом (0 или 1) каждый сосед к ней обращён;
	// прежнее содержимое обоих списков стирается
	private static void CollectNext(TrackConnection cur, Vector3 exitPoint, List<TrackConnection> candidates, List<float> sides)
	{
		candidates.Clear();
		sides.Clear();
		try
		{
			// оба конца секции (cur и его InnerConnection) перебираются без массива:
			// прежде на каждый вызов создавался TrackConnection[2]
			for (int side = 0; side < 2; side++)
			{
				var neighbor = side == 0 ? cur : cur.InnerConnection;
				if (neighbor == null)
				{
					continue;
				}
				for (int i = 0; i < neighbor.OuterConnectionCount; i++)
				{
					var outerConnection = neighbor.GetOuterConnection(i);
					if (outerConnection == null || candidates.Contains(outerConnection))
					{
						continue;
					}
					var track = outerConnection.Track;
					if (track == null || !track.IsBuilt)
					{
						continue;
					}
					float toStart = (outerConnection.Evaluate(0f) - exitPoint).sqrMagnitude;
					float toEnd = (outerConnection.Evaluate(1f) - exitPoint).sqrMagnitude;
					if (toStart < 0.25f || toEnd < 0.25f)
					{
						candidates.Add(outerConnection);
						sides.Add(toStart > toEnd ? 1f : 0f);
					}
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"VehiclePositionStream.CollectNext failed: {ex.Message}");
		}
	}

	// раскладка цепочки в плоские массивы для WalkChainPure — один раз на пару
	// снимков, вместе с самой цепочкой (прежде три массива создавались в WalkChain
	// на каждый кадр интерполяции)
	private static void PackChain(ClientSample a)
	{
		var chain = a.Chain;
		int count = chain != null ? chain.Count : 0;
		if (count == 0)
		{
			a.ChainEntries = null;
			a.ChainExits = null;
			a.ChainLengths = null;
			return;
		}
		var entries = new float[count];
		var exits = new float[count];
		var lengths = new float[count];
		for (int i = 0; i < count; i++)
		{
			entries[i] = chain[i].EntryPos;
			exits[i] = chain[i].ExitPos;
			lengths[i] = Math.Max(0.0001f, chain[i].Conn.Length);
		}
		a.ChainEntries = entries;
		a.ChainExits = exits;
		a.ChainLengths = lengths;
	}

	private static bool WalkChain(List<ChainHop> chain, float[] entryPositions, float[] exitPositions, float[] lengths,
		float distance, out TrackConnection conn, out float pos)
	{
		conn = null;
		pos = 0f;
		if (chain == null || chain.Count == 0)
		{
			return false;
		}
		int hopIndex = WalkChainPure(entryPositions, exitPositions, lengths, Math.Max(0f, distance), out pos);
		if (hopIndex < 0)
		{
			return false;
		}
		conn = chain[hopIndex].Conn;
		return true;
	}

	public static int WalkChainPure(float[] entryPos, float[] exitPos, float[] connLengths, float distance, out float pos)
	{
		pos = 0f;
		if (entryPos == null
			|| exitPos == null
			|| connLengths == null
			|| entryPos.Length == 0
			|| entryPos.Length != exitPos.Length
			|| entryPos.Length != connLengths.Length)
		{
			return -1;
		}
		float remaining = Math.Max(0f, distance);
		for (int i = 0; i < entryPos.Length; i++)
		{
			float length = Math.Max(0.0001f, connLengths[i]);
			float hopDistance = Math.Abs(exitPos[i] - entryPos[i]) * length;
			if (remaining > hopDistance && i < entryPos.Length - 1)
			{
				remaining -= hopDistance;
				continue;
			}
			float step = Math.Min(remaining, hopDistance);
			pos = Mathf.Clamp01(entryPos[i] + Math.Sign(exitPos[i] - entryPos[i]) * (step / length));
			return i;
		}
		pos = Mathf.Clamp01(exitPos[entryPos.Length - 1]);
		return entryPos.Length - 1;
	}

	public static bool AdvanceAlong(TrackConnection conn, float pos,
		float distance, int dirSign, out TrackConnection outConn, out float outPos)
	{
		outConn = conn;
		outPos = pos;
		try
		{
			if (dirSign == 0)
			{
				dirSign = 1;
			}
			using var candidates = PooledList<TrackConnection>.Take();
			using var sides = PooledList<float>.Take();
			float remaining = distance;
			var current = conn;
			float currentPos = pos;
			float direction = dirSign;
			int hops = 0;
			while (remaining > 0.0001f)
			{
				if (hops++ > MaxAdvanceHops)
				{
					return false;
				}
				float endPos = direction >= 0f ? 1f : 0f;
				float distanceToEnd = Math.Abs(endPos - currentPos) * Math.Max(0.0001f, current.Length);
				if (remaining < distanceToEnd)
				{
					outConn = current;
					outPos = Mathf.Clamp01(currentPos + direction * (remaining / Math.Max(0.0001f, current.Length)));
					return true;
				}
				remaining -= distanceToEnd;
				var endPoint = current.Evaluate(endPos);
				CollectNext(current, endPoint, candidates, sides);
				if (candidates.Count > 1)
				{
					return false;
				}
				var next = candidates.Count == 1 ? candidates[0] : null;
				if (next == null)
				{
					outConn = current;
					outPos = endPos;
					return true;
				}
				float nextEntryPos = sides[0];
				direction = (nextEntryPos < 0.5f) ? 1f : (-1f);
				current = next;
				currentPos = nextEntryPos;
			}
			outConn = current;
			outPos = currentPos;
			return true;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("VehiclePositionStream.AdvanceAlong", swallowed);
			return false;
		}
	}

	private static TrackConnection ResolveCached(ClientSample s)
	{
		if (s.FrontConn != null)
		{
			return s.FrontConn;
		}
		s.FrontConn = VehicleSync.ResolveConnectionPublic(s.Front);
		return s.FrontConn;
	}
}
