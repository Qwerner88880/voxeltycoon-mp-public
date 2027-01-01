using System;
using System.Collections.Generic;
using System.Linq;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Electricity;
using VoxelTycoon.Researches;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Ошибки отката сноса, найденные в игре 31.12.2026: каждая — отдельный шаг rollback_case name=<случай>, который
// без исправления даёт ok=0. Всё делает хост, снос срывается сразу после того, как постройка снесена.
public sealed partial class LiveTestScript
{
	private Lab _caseLab;

	// опоры убирает следующий кадр: игра не умеет снести опору в том же кадре, где с неё сняли значок
	private readonly List<Pole> _casePoles = new();

	private int _casePolesFrame;

	private int _caseDays;

	private bool RunRollbackCase(string name, out string reason)
	{
		string fault;
		try
		{
			fault = name switch
			{
				"occupied_station" => OccupiedStation(),
				"half_wire" => HalfWire(),
				"two_wires" => TwoWiresInOneFrame(),
				"station_routes" => StationRoutes(),
				"lab_start" => StartLab(),
				"lab_rollback" => RollBackLab(),
				"lab_day" => LabDayCounted(1),
				"lab_last_day" => LastLabDay(),
				"lab_complete" => LabCompleted(),
				"route_kept" => RouteKept(),
				_ => "unknown_case"
			};
		}
		catch (Exception ex)
		{
			MpLog.Error($"LIVETEST rollback_case {name}: {ex}");
			fault = "threw_" + ex.GetType().Name;
		}
		reason = fault ?? "ok";
		return fault == null;
	}

	// Игра не создаёт маршрут без имени: машина, снятая ради него с прежнего, обязана туда вернуться
	private static string RouteKept()
	{
		var routes = LazyManager<VehicleRouteManager>.Current;
		var route = routes.Routes.ToList().FirstOrDefault(r => r.Vehicles.Count == 1 && r.Vehicles[0].Schedule.GetTasks().Count > 1);
		if (route == null)
		{
			return "no_route";
		}
		var vehicle = route.Vehicles[0];
		int tasks = vehicle.Schedule.GetTasks().Count;
		int count = routes.Routes.Count;
		try
		{
			routes.Create("", vehicle);
			return "created";
		}
		catch (ArgumentException)
		{
			return vehicle.Route == route && route.Vehicles.Contains(vehicle) && !route.IsDead
				&& vehicle.Schedule.GetTasks().Count == tasks && routes.Routes.Count == count ? null : "route_lost";
		}
	}

	private static RollbackOutcome DemolishAndRollBack(params Building[] targets)
	{
		bool suppressed = DemolitionSync.SuppressSend;
		DemolitionSync.SuppressSend = true;
		try
		{
			MutationJournal.Open();
			try
			{
				BuildCapture.ApplyObstacles(targets.Select(BuildCapture.RefOf).ToArray());
			}
			finally
			{
				// снос мог упасть на полпути: снесённое всё равно возвращается
				MutationJournal.Rollback();
			}
			return MutationJournal.Outcome;
		}
		finally
		{
			// открытый журнал испортил бы следующие шаги
			MutationJournal.Close();
			DemolitionSync.SuppressSend = suppressed;
		}
	}

	private static IEnumerable<VehicleStation> Stations(bool occupied)
	{
		return LazyManager<BuildingManager>.Current.GetAll().ToList().OfType<VehicleStation>()
			.Where(station => station.IsBuilt && Enumerable.Range(0, station.ChildrenCount).Any(i => station.GetChild(i) is Track { CanBeRemovedSafe: false }) == occupied);
	}

	// Шаг ждёт (см. Tick) поезда у вокзала или нужного места дня лаборатории: пока входит гость, игра стоит.
	// Не дождался — строки шага нет, и вердикт это провалит
	private bool CaseMustWait(string name)
	{
		return name switch
		{
			"occupied_station" => !Stations(true).Any(),
			"lab_rollback" => _caseLab != null && (_caseLab.State != LabState.Researching || _caseLab.Progress < 0.2f),
			"lab_day" or "lab_complete" => _caseFeeding || _caseLab != null && _caseLab.State == LabState.Researching,
			_ => false
		};
	}

	private string OccupiedStation()
	{
		var station = Stations(true).First();
		_actionTarget = KeyOfBuilding(station);
		var report = OperationImpact.ValidateRemoval(new List<Building> { station }, null);
		return report.ForbiddenKinds.Contains(OperationImpact.ForbidReason.Occupancy) ? null : "demolition_under_a_train_allowed";
	}

	private Pole[] PlacePoles(int count)
	{
		var poles = new Pole[count];
		for (int i = 0; i < count; i++)
		{
			poles[i] = UnityEngine.Object.Instantiate(Manager<AssetLibrary>.Current.Get<Pole>("base/wooden.pole"));
			SetGhostOwner(poles[i], ActorCompany());
			poles[i].Build(ResolvePosition(poles[i]));
		}
		return poles;
	}

	private string WithPoles(int count, Func<Pole[], string> check)
	{
		bool suppressed = DemolitionSync.SuppressSend;
		DemolitionSync.SuppressSend = true;
		try
		{
			var poles = PlacePoles(count);
			_casePoles.AddRange(poles);
			_casePolesFrame = UnityEngine.Time.frameCount;
			return check(poles);
		}
		finally
		{
			DemolitionSync.SuppressSend = suppressed;
		}
	}

	private string HalfWire()
	{
		return WithPoles(2, poles =>
		{
			WireSync.Connect(poles[0], poles[1]);
			poles[1]._wires.Clear();
			WireSync.Connect(poles[0], poles[1]);
			return poles.All(pole => pole._wires.Count == 1) ? null : $"wires_{poles[0]._wires.Count}_{poles[1]._wires.Count}";
		});
	}

	// Значок «ни с чем не соединена» появляется у опоры, когда сносят её соседку; второй провод в том же кадре
	// убирал его ещё раз и падал
	private string TwoWiresInOneFrame()
	{
		return WithPoles(4, poles =>
		{
			WireSync.Connect(poles[0], poles[1]);
			poles[1].Remove(true);
			WireSync.Connect(poles[0], poles[2]);
			WireSync.Connect(poles[0], poles[3]);
			return poles[0]._wires.Count == 2 ? null : $"wires_{poles[0]._wires.Count}";
		});
	}

	private string StationRoutes()
	{
		var stations = Stations(false).Where(s => s.VirtualWarehouse != null).ToList();
		var target = stations.FirstOrDefault(s => !OperationImpact.ValidateRemoval(new List<Building> { s }, null).ForbiddenKinds.Contains(OperationImpact.ForbidReason.Occupancy));
		var source = stations.FirstOrDefault(s => s != target);
		if (target == null || source == null)
		{
			return "two_free_passenger_stations_not_found";
		}
		_actionTarget = KeyOfBuilding(target);
		int id = target.Id;
		var item = VirtualWarehouse.PassengerItem;
		var routes = LazyManager<CachedRoutePathfinder>.Current;
		routes.GetDelayedRoute(item, source, target);
		if (DemolishAndRollBack(target) == RollbackOutcome.Failed)
		{
			return "rollback_failed";
		}
		var returned = (VehicleStation)LazyManager<BuildingManager>.Current.FindById(id);
		return ReferenceEquals(routes.GetDelayedRoute(item, source, returned).TargetStation, returned) ? null : "route_leads_to_demolished_station";
	}

	private static int DaysDone(Lab lab)
	{
		return LazyManager<ResearchManager>.Current.GetCompletedDays(lab.Research);
	}

	// привозит ровно то, чего лаборатория ждёт на день
	private static void Feed(Lab lab)
	{
		var needed = lab.Research.GetItemsPerDay();
		for (int i = 0; i < needed.Count; i++)
		{
			for (int left = lab.GetRequiredCountLeft(needed[i].Item); left > 0; left--)
			{
				lab.TryAcceptTransaction(default, default, ItemTransaction.Take(needed[i].Item), false);
			}
		}
	}

	private string StartLab()
	{
		var manager = LazyManager<ResearchManager>.Current;
		_caseLab = LazyManager<BuildingManager>.Current.GetAll().ToList().OfType<Lab>().FirstOrDefault(lab => lab.IsBuilt);
		var research = manager.GetAll().ToList().FirstOrDefault(r => !r.Hidden && r.Goal == null && r.Days >= 4 && r.GetItemsPerDay().Count > 0
			&& !manager.IsCompleted(r) && manager.GetCompletedDays(r) == 0 && r.GetLockedParentResearches().Count == 0);
		if (_caseLab == null || research == null)
		{
			return _caseLab == null ? "lab_not_found" : "research_not_found";
		}
		_actionTarget = KeyOfBuilding(_caseLab);
		_caseLab.IsEnabled = true;
		_caseLab.Research = research;
		_caseFeeding = true;
		return null;
	}

	// лаборатория просит сырьё только со следующего кадра
	private bool _caseFeeding;

	private void TickRollbackCases()
	{
		if (_casePoles.Count > 0 && UnityEngine.Time.frameCount > _casePolesFrame + 1)
		{
			bool suppressed = DemolitionSync.SuppressSend;
			// сначала очистить: опора, которую снести не вышло, не должна падать каждый кадр
			var poles = _casePoles.Where(pole => pole != null && !pole.IsDestroyed).ToList();
			_casePoles.Clear();
			DemolitionSync.SuppressSend = true;
			try
			{
				foreach (var pole in poles)
				{
					pole.Remove(true);
				}
			}
			finally
			{
				DemolitionSync.SuppressSend = suppressed;
			}
		}
		if (_caseFeeding && _caseLab.State == LabState.WaitingForResources)
		{
			Feed(_caseLab);
			_caseFeeding = false;
		}
	}

	// снос и возврат идут в одном кадре: допуск только на запись и чтение чисел
	private static double[] Numbers(Lab lab)
	{
		return new[]
		{
			lab.Progress, lab.MoneySpentCounter.Lifetime, lab.ItemsSpentCounter.Lifetime, lab.DaysCompletedCounter.Lifetime,
			DaysDone(lab), LazyManager<ResearchManager>.Current.GetRemainingDays(lab.Research)
		};
	}

	private static string Describe(Lab lab)
	{
		return $"{lab.Research.AssetId}/{lab.State}/{lab.Progress:0.000}/{lab.ItemsSpentCounter.Lifetime}/{lab.DaysCompletedCounter.Lifetime}/{lab.MoneySpentCounter.Lifetime:0}/"
			+ $"{DaysDone(lab)}/{LazyManager<ResearchManager>.Current.GetRemainingDays(lab.Research)}";
	}

	private string RollBackLab()
	{
		if (_caseLab.State != LabState.Researching || _caseLab.Progress <= 0f)
		{
			return "lab_is_not_working_" + _caseLab.State;
		}
		_actionTarget = KeyOfBuilding(_caseLab);
		string before = Describe(_caseLab);
		var numbers = Numbers(_caseLab);
		var (research, state) = (_caseLab.Research, _caseLab.State);
		_caseDays = DaysDone(_caseLab);
		int id = _caseLab.Id;
		var outcome = DemolishAndRollBack(_caseLab);
		_caseLab = (Lab)LazyManager<BuildingManager>.Current.FindById(id);
		string after = Describe(_caseLab);
		MpLog.Info($"LIVETEST rollback_case lab {outcome}: {before} -> {after}");
		bool same = _caseLab.Research == research && _caseLab.State == state
			&& Numbers(_caseLab).Zip(numbers, (now, was) => Math.Abs(now - was)).All(difference => difference < 0.0001);
		return outcome == RollbackOutcome.Full && same ? null : "lab_changed";
	}

	private string LabDayCounted(int days)
	{
		MpLog.Info($"LIVETEST rollback_case lab now: {Describe(_caseLab)}, days at rollback {_caseDays}");
		return DaysDone(_caseLab) != _caseDays + days ? $"days_{DaysDone(_caseLab) - _caseDays}"
			: _caseLab.State == LabState.WaitingForResources ? null : "lab_stopped_" + _caseLab.State;
	}

	private string LastLabDay()
	{
		var manager = LazyManager<ResearchManager>.Current;
		int before = DaysDone(_caseLab);
		int days = _caseLab.Research.Days - before - 1;
		for (int i = 0; i < days; i++)
		{
			manager.CompleteDay(_caseLab.Research);
		}
		if (DaysDone(_caseLab) != before + days)
		{
			return $"days_{DaysDone(_caseLab) - before}_of_{days}";
		}
		_caseFeeding = true;
		return null;
	}

	private string LabCompleted()
	{
		_actionTarget = KeyOfBuilding(_caseLab);
		MpLog.Info($"LIVETEST rollback_case lab now: {Describe(_caseLab)}");
		return LazyManager<ResearchManager>.Current.IsCompleted(_caseLab.Research) ? null : "research_not_completed";
	}
}
