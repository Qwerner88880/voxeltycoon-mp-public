using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools;
using VoxelTycoon.Tools.Remover;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

// Железнодорожные переезды 0.90 на стенде: дорога поперёк рельсов, по которым ходят поезда
// (build_crossing), её снос (demolish_crossing) и самописец шлагбаума у обеих сторон.
// Ожидаемые деньги считает сама игра на стороне действия, списывает и возвращает хост
public sealed partial class LiveTestScript
{
	private const BindingFlags AnyMember = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

	private const float RailTrafficInterval = 0.2f;

	private const float CrossingListInterval = 10f;

	// Прямого участка длиннее этого не ищем: предупреждение подаётся за 4 секунды хода
	private const int MaxRun = 60;

	// Рельсы, по которым на глазах этой стороны прошёл поезд: переезд на мёртвой ветке
	// ничего не сказал бы о шлагбауме
	private readonly Dictionary<Rail, int> _railTraffic = new();

	private readonly Dictionary<object, float> _crossingClosedSince = new();

	private readonly HashSet<object> _crossingOccupied = new();

	// Клетки дороги последнего переезда этой стороны — их убирает demolish_crossing
	private readonly List<Xyz> _crossingCells = new();

	// Последние кадры поездов: срыв шлагбаума редкий, и без них причину в журнале не найти
	private const int TraceFrames = 10;

	private readonly Queue<(int Frame, float Time, int Id, Vector3 Front, Vector3 Rear, float Velocity, float Delay, float Offset, long Guessed, long Held)> _trainTrace = new();

	private float _railTrafficDueAt;

	private float _crossingListDueAt;

	private string _crossingList;

	private bool ScenarioHas(string kind)
	{
		return _actions.Exists(action => action.Kind == kind);
	}

	private void TickCrossings(float elapsed)
	{
		if (elapsed >= _railTrafficDueAt)
		{
			_railTrafficDueAt = elapsed + RailTrafficInterval;
			NoteRailTraffic();
		}
		TraceTrains();
		WatchBarriers(elapsed);
		var origins = new List<string>();
		foreach (object section in LevelCrossings.Sections())
		{
			Xyz at = CrossingRoads(section)[0].Position;
			origins.Add($"{at.X},{at.Y},{at.Z}");
		}
		origins.Sort(StringComparer.Ordinal);
		string list = origins.Count == 0 ? "-" : string.Join(";", origins);
		if (list == _crossingList && elapsed < _crossingListDueAt)
		{
			return;
		}
		_crossingList = list;
		_crossingListDueAt = elapsed + CrossingListInterval;
		MpLog.Info($"LIVETEST-CROSSINGS t={elapsed:0} role={LiveTest.Role} count={origins.Count} at={list}");
	}

	private void TraceTrains()
	{
		while (_trainTrace.Count > 0 && _trainTrace.Peek().Frame <= Time.frameCount - TraceFrames)
		{
			_trainTrace.Dequeue();
		}
		var stream = ModEntry.VehiclePositions;
		var vehicles = LazyManager<VehicleManager>.Current.GetAll();
		for (int i = 0; i < vehicles.Count; i++)
		{
			if (vehicles[i] is Train { FrontBound.Connection: not null, RearBound.Connection: not null } train)
			{
				_trainTrace.Enqueue((Time.frameCount, Time.time, train.Id, train.FrontBound.ToWorldPoint(), train.RearBound.ToWorldPoint(), train.Velocity,
					stream?.ClientRenderDelayMs ?? 0f, stream?.ClientClockOffsetMs ?? 0f, stream?.ClientExtrapolated ?? 0, stream?.ClientAheadHolds ?? 0));
			}
		}
	}

	private void WriteTrace()
	{
		foreach (var row in _trainTrace)
		{
			MpLog.Info($"LIVETEST-CROSSING-TRACE frame={row.Frame} time={Invariant(row.Time)} vehicle={row.Id} front={Invariant(row.Front.x)},{Invariant(row.Front.z)} "
				+ $"rear={Invariant(row.Rear.x)},{Invariant(row.Rear.z)} speed={Invariant(row.Velocity)} delay={Invariant(row.Delay)} offset={Invariant(row.Offset)} guessed={row.Guessed} held={row.Held}");
		}
	}

	private void NoteRailTraffic()
	{
		var vehicles = LazyManager<VehicleManager>.Current.GetAll();
		for (int i = 0; i < vehicles.Count; i++)
		{
			if (vehicles[i] is Train train && train.Velocity > 1f && train.FrontBound.Connection?.Track is Rail rail)
			{
				_railTraffic.TryGetValue(rail, out int passes);
				_railTraffic[rail] = passes + 1;
			}
		}
	}

	// Поезд въехал на переезд: сколько секунд до этого шлагбаум уже был закрыт. lead=0 — закрылся
	// только от самого поезда, машины видели открытый переезд до последнего
	private void WatchBarriers(float elapsed)
	{
		foreach (object section in LevelCrossings.Sections())
		{
			bool occupied = (bool)CrossingValue(section, "Occupied");
			float warnedUntil = (float)CrossingValue(section, "WarningUntil");
			float barrier = (float)CrossingValue(CrossingValue(section, "Owner"), "Closed");
			// предупреждение живёт полсекунды, а на x8 столько длится один затянувшийся кадр: срок вышел
			// внутри текущего кадра — поезд ещё не успел его продлить, это не открытие
			if (!occupied && warnedUntil <= Time.time && warnedUntil > Time.time - Time.deltaTime && _crossingClosedSince.ContainsKey(section))
			{
				MpLog.Info($"LIVETEST-CROSSING-LAPSE t={elapsed:0} role={LiveTest.Role} frame={Invariant(Time.deltaTime)} closed={Invariant(barrier)}");
			}
			if (!occupied && warnedUntil <= Time.time - Time.deltaTime)
			{
				_crossingClosedSince.Remove(section);
				_crossingOccupied.Remove(section);
				continue;
			}
			if (!_crossingClosedSince.TryGetValue(section, out float since))
			{
				since = Time.time;
				_crossingClosedSince[section] = since;
			}
			if (!occupied || !_crossingOccupied.Add(section))
			{
				continue;
			}
			Road road = CrossingRoads(section)[0];
			Train train = TrainNear(road.Position);
			MpLog.Info($"LIVETEST-CROSSING-PASS t={elapsed:0} role={LiveTest.Role} at={road.Position.X},{road.Position.Y},{road.Position.Z} "
				+ $"lead={Invariant(Time.time - since)} closed={Invariant(barrier)} vehicle={(train != null ? train.Id : 0)} "
				+ $"speed={Invariant(train != null ? train.Velocity : 0f)} flipping={(train != null && train.IsFlipping ? 1 : 0)}");
			if (Time.time <= since && !LiveTest.IsHost)
			{
				WriteTrace();
			}
		}
	}

	private static Train TrainNear(Xyz cell)
	{
		var vehicles = LazyManager<VehicleManager>.Current.GetAll();
		var point = new Vector3(cell.X, cell.Y, cell.Z);
		Train nearest = null;
		float best = float.MaxValue;
		for (int i = 0; i < vehicles.Count; i++)
		{
			if (vehicles[i] is not Train train || train.FrontBound.Connection == null)
			{
				continue;
			}
			float distance = (train.FrontBound.ToWorldPoint() - point).sqrMagnitude;
			if (distance < best)
			{
				best = distance;
				nearest = train;
			}
		}
		return nearest;
	}

	// Гость, вошедший посреди разворота поезда, хранит этот признак до конца сессии: снимает его
	// только движение, а оно считается у хоста. Момент входа не выбрать, поэтому шаг ставит сам
	private bool KeepTrainsFlipping(out string reason)
	{
		var behavior = typeof(Vehicle).GetProperty("FlipBehavior", AnyMember);
		int marked = 0;
		var vehicles = LazyManager<VehicleManager>.Current.GetAll();
		for (int i = 0; i < vehicles.Count; i++)
		{
			if (vehicles[i] is Train train)
			{
				behavior.SetValue(train, VehicleFlipBehavior.Reverse, null);
				marked += train.IsFlipping ? 1 : 0;
			}
		}
		_actionTarget = $"trains:{marked}";
		reason = marked > 0 ? "ok" : "no_trains";
		return marked > 0;
	}

	private bool BuildCrossing(Company actor, bool guest, out string reason)
	{
		if (guest && !SessionController.CanSubmitCommands)
		{
			reason = "guest_session_not_ready";
			return false;
		}
		if (!TryFindCrossingSite(out var cells, out int assetId, out BuildingRotation rotation, out string seen))
		{
			MpLog.Info($"LIVETEST-SCRIPT: crossing site not found: {seen}");
			reason = "crossing_site_not_found";
			return false;
		}
		var pieces = new List<Track>();
		double price = 0.0;
		double surcharge = 0.0;
		try
		{
			for (int i = 0; i < cells.Count; i++)
			{
				Track piece = TakeTrackSegment(TrackKind.Road, assetId, rotation);
				piece.Place(cells[i], true);
				piece.Company = actor;
				price += piece.Price;
				pieces.Add(piece);
			}
			for (int i = 0; i < pieces.Count; i++)
			{
				pieces[i].Build(pieces[i].Position, null);
			}
			var onRails = (Road)pieces[1];
			object section = LevelCrossings.SectionOf(onRails);
			if (section == null)
			{
				RemoveTrackGhosts(pieces);
				reason = "crossing_not_formed";
				return false;
			}
			surcharge = LevelCrossings.SurchargeCompletedBy(onRails);
		}
		catch (Exception ex)
		{
			MpLog.Error($"LIVETEST-SCRIPT: crossing build failed: {ex.Message}");
			RemoveTrackGhosts(pieces);
			reason = "crossing_build_failed";
			return false;
		}
		if (!actor.HasInfiniteMoney)
		{
			actor.AddMoney(0.0 - price - surcharge, BudgetItem.Buildings);
		}
		_crossingCells.Clear();
		_crossingCells.AddRange(cells);
		var first = pieces[0];
		_actionTarget = $"building:{first.AssetId}@{first.Position.X},{first.Position.Y},{first.Position.Z}";
		MpLog.Info($"LIVETEST-CROSSING-BUILD t={_gameAtSeconds:0} role={LiveTest.Role} at={cells[1].X},{cells[1].Y},{cells[1].Z} "
			+ $"pieces={pieces.Count} price={Invariant(price)} surcharge={Invariant(surcharge)} expected={Invariant(price + surcharge)} {seen}");
		TrackBuildSync.ReportPlayerBuild(TrackKind.Road, pieces);
		reason = guest ? "sent" : "ok";
		return true;
	}

	// Пока на переезде или перед ним поезд, инструмент сноса его не трогает — шаг ждёт просвета
	private bool CrossingBusy()
	{
		foreach (object section in LevelCrossings.Sections())
		{
			if (_crossingCells.Contains(CrossingRoads(section)[0].Position)
				&& ((bool)CrossingValue(section, "Occupied") || (float)CrossingValue(section, "WarningUntil") > Time.time))
			{
				return true;
			}
		}
		return false;
	}

	// Снос всей дороги переезда, кусок за куском, как обработчик сноса игры (часть кусков переезда
	// он снести не даёт). Ожидаемый возврат — подсказка игры для тех же кусков
	private bool DemolishCrossing(bool guest, out string reason)
	{
		var pieces = new List<Road>();
		foreach (Xyz cell in _crossingCells)
		{
			// на клетке переезда лежат и дорога, и рельс
			Road road = FindBuiltBuildingOf<Road>(cell, _ => true);
			if (road != null)
			{
				pieces.Add(road);
			}
		}
		if (pieces.Count == 0 || pieces.Count != _crossingCells.Count)
		{
			reason = $"crossing_pieces_found_{pieces.Count}_of_{_crossingCells.Count}";
			return false;
		}
		if (guest && !SessionController.CanSubmitCommands)
		{
			reason = "guest_session_not_ready";
			return false;
		}
		var counter = new PriceCounter();
		foreach (Road piece in pieces)
		{
			counter.Add(piece, RemoveHelper.GetRemovePrice(piece.Company, piece.BuildTime, piece.Price));
			LevelCrossings.AddCrossingRefund(counter, piece);
		}
		double own = RemoveHelper.GetRemovePrice(pieces[0].Company, pieces[0].BuildTime, pieces[0].Price) * pieces.Count;
		_actionTarget = $"building:{pieces[0].AssetId}@{_crossingCells[0].X},{_crossingCells[0].Y},{_crossingCells[0].Z}";
		MpLog.Info($"LIVETEST-CROSSING-REMOVE t={_gameAtSeconds:0} role={LiveTest.Role} at={_crossingCells[1].X},{_crossingCells[1].Y},{_crossingCells[1].Z} "
			+ $"pieces={pieces.Count} refund={Invariant(0.0 - own)} surcharge={Invariant(own - counter.Value)} expected={Invariant(0.0 - counter.Value)}");
		foreach (Road piece in pieces)
		{
			piece.Remove(true);
		}
		_crossingCells.Clear();
		reason = guest ? "sent" : "ok";
		return true;
	}

	// Место: три прямых рельса подряд, по которым ходят поезда, и ровная свободная земля по обе
	// стороны. Из подходящих — с самым длинным прямым подходом: за развилкой гость поезда не видит
	private bool TryFindCrossingSite(out List<Xyz> cells, out int assetId, out BuildingRotation rotation, out string seen)
	{
		cells = null;
		rotation = default;
		assetId = 0;
		int straight = 0;
		int plain = 0;
		int bestRun = -1;
		int bestPasses = 0;
		if (!ResolveTrackAsset(new ScriptAction(), TrackKind.Road, out assetId, out _, out _))
		{
			seen = "road asset unknown";
			return false;
		}
		foreach (var entry in _railTraffic)
		{
			Rail middle = entry.Key;
			if (middle == null || !middle.IsBuilt || middle.IsDestroyed || middle.Type != RailType.Straight)
			{
				continue;
			}
			straight++;
			var along = middle.Size.X == 2 ? new Xyz(0, 0, 1) : new Xyz(1, 0, 0);
			Rail first = StraightRail(middle, along * -1);
			Rail last = StraightRail(middle, along);
			if (!CanCarryCrossing(first) || !CanCarryCrossing(middle) || !CanCarryCrossing(last))
			{
				continue;
			}
			plain++;
			var across = new Xyz(along.Z, 0, along.X);
			if (!TryRoadRotation(assetId, across, out BuildingRotation turned, out Xyz size))
			{
				continue;
			}
			// по две свободные клетки с каждой стороны: на ближней стоит кусок дороги, дальняя
			// пуста — чужая дорога впритык превратила бы торец в соединитель
			if (!CanBuildHelper.CanBuild(first.Position - across, size) || !CanBuildHelper.CanBuild(first.Position - across * 2, size)
				|| !CanBuildHelper.CanBuild(first.Position + across * 2, size) || !CanBuildHelper.CanBuild(first.Position + across * 3, size))
			{
				continue;
			}
			int run = Math.Min(StraightRun(first, along * -1), StraightRun(last, along));
			if (run < bestRun || run == bestRun && entry.Value <= bestPasses)
			{
				continue;
			}
			bestRun = run;
			bestPasses = entry.Value;
			rotation = turned;
			cells = new List<Xyz>
			{
				first.Position - across, first.Position, first.Position + across, first.Position + across * 2
			};
		}
		seen = $"travelled={_railTraffic.Count} straight={straight} plain={plain} run={bestRun} passes={bestPasses}";
		return cells != null;
	}

	// Условия CrossingPlan.TryOverlap: такой рельс инструмент дороги разрешил бы перекрыть
	private static bool CanCarryCrossing(Rail rail)
	{
		return rail != null && LevelCrossings.SectionOf(rail) == null && rail.Parent == null && !rail.WithEmbankment
			&& rail.LinkedRailCount == 0 && rail.SignalCount == 0 && rail.UnitCount == 0;
	}

	private static Rail StraightRail(Rail from, Xyz step)
	{
		return FindBuiltBuildingOf<Rail>(from.Position + step, rail => rail.Type == RailType.Straight
			&& rail.AssetId == from.AssetId && rail.Size == from.Size);
	}

	private static int StraightRun(Rail from, Xyz step)
	{
		int run = 0;
		for (Rail rail = StraightRail(from, step); rail != null && run < MaxRun; rail = StraightRail(rail, step))
		{
			run++;
		}
		return run;
	}

	private static T FindBuiltBuildingOf<T>(Xyz position, Func<T, bool> fits) where T : Building
	{
		var here = new List<T>();
		Manager<WorldManager>.Current.GetBuildingList(position, here);
		return here.Find(building => building.IsBuilt && building.Position == position && fits(building));
	}

	private static bool TryRoadRotation(int assetId, Xyz across, out BuildingRotation rotation, out Xyz size)
	{
		for (int r = 0; r < 4; r++)
		{
			rotation = (BuildingRotation)r;
			if (!AssetAvailable(TrackKind.Road, assetId, rotation))
			{
				continue;
			}
			size = LazyManager<RoadManager>.Current.GetAsset(assetId, rotation, RoadType.Straight, false).GetSize(rotation);
			if (across.X != 0 ? size.X == 1 && size.Z == 3 : size.X == 3 && size.Z == 1)
			{
				return true;
			}
		}
		rotation = default;
		size = default;
		return false;
	}

	private static Road[] CrossingRoads(object section)
	{
		return (Road[])CrossingValue(section, "Roads");
	}

	private static object CrossingValue(object section, string property)
	{
		return section.GetType().GetProperty(property, AnyMember).GetValue(section, null);
	}

	private static string Invariant(double value)
	{
		return value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
	}
}
