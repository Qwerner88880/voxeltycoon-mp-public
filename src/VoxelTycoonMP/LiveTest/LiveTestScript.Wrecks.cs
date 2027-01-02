using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Аварии на стенде: взрыв под едущей машиной и поездом (crash name=car|train), машина, заглохшая
// на переезде перед поездом (crash name=crossing), дорога под водой (crash name=water) и уборка обломков кнопкой окна (remove_wreck).
// Разбивает машины сама игра; самописец обеих сторон говорит, кто разбит и где лежит
public sealed partial class LiveTestScript
{
	private const float WreckListInterval = 10f;

	private const int BlastRadius = 2;

	// игра топит машину, когда вода выше её точек больше чем на клетку
	private const int FloodDepth = 3;

	private float _wreckListDueAt;

	private string _wreckList;

	private void TickWrecks(float elapsed)
	{
		var wrecked = new List<string>();
		var wet = new List<int>();
		foreach (Vehicle vehicle in LazyManager<VehicleManager>.Current.GetAll().ToList())
		{
			if (vehicle.IsWrecked)
			{
				Vector3 at = vehicle.Units[0].Transform.position;
				wrecked.Add($"{vehicle.Id}@{at.x:0},{at.y:0},{at.z:0}");
				if (WaterNear(at))
				{
					wet.Add(vehicle.Id);
				}
			}
		}
		// обломки ещё катятся: записываем состав сразу, место — по расписанию
		string list = string.Join(";", wrecked.ConvertAll(entry => entry.Split('@')[0]));
		if (list == _wreckList && elapsed < _wreckListDueAt)
		{
			return;
		}
		_wreckList = list;
		_wreckListDueAt = elapsed + WreckListInterval;
		MpLog.Info($"LIVETEST-WRECKS t={elapsed:0} role={LiveTest.Role} count={wrecked.Count} at={(wrecked.Count == 0 ? "-" : string.Join(";", wrecked))} "
			+ $"wet={(wet.Count == 0 ? "-" : string.Join(";", wet))}");
	}

	// обломки отлетают от места, поэтому вода ищется рядом с ними
	private static bool WaterNear(Vector3 at)
	{
		var world = Manager<WorldManager>.Current;
		for (int x = -3; x <= 3; x++)
		{
			for (int z = -3; z <= 3; z++)
			{
				if (IsWater(world, new Xz(Mathf.FloorToInt(at.x) + x, Mathf.FloorToInt(at.z) + z), out _))
				{
					return true;
				}
			}
		}
		return false;
	}

	private bool Crash(string how, bool guest, out string reason)
	{
		return how switch
		{
			"crossing" => StallOnCrossing(out reason),
			"track" => RemoveRoadUnder(guest, out reason),
			"water" => Flood(out reason),
			_ => BlastUnder(how, out reason)
		};
	}

	private const float StandingCarWait = 20f;

	// Дорога исчезла из-под машины: у хоста машина разбивается. Гостю хост обязан отказать, как бульдозеру игры;
	// машину берём стоящую — едущая покинула бы кусок, пока просьба идёт
	private bool RemoveRoadUnder(bool guest, out string reason)
	{
		Vehicle vehicle = CarOnOwnRoad(standing: guest);
		if (vehicle == null)
		{
			reason = "nobody_on_own_road";
			return false;
		}
		_actionTarget = $"vehicle:{vehicle.Id}";
		((Road)vehicle.FrontBound.Connection.Track).Remove(true);
		reason = guest ? "sent" : vehicle.IsWrecked ? "ok" : "road_removed_vehicle_intact";
		return guest || vehicle.IsWrecked;
	}

	private static Vehicle CarOnOwnRoad(bool standing)
	{
		return LazyManager<VehicleManager>.Current.GetAll().ToList().Find(vehicle => vehicle is Car && vehicle.CanWreck && !vehicle.IsInDepot
			&& standing == vehicle.Velocity < 0.05f && vehicle.Company == Company.Current
			&& vehicle.FrontBound.Connection?.Track is Road { IsBuilt: true } road && road.Parent == null && road.Company == vehicle.Company);
	}

	// Шагу пора, но мир ещё не в том виде. Стоит ли машина на своей дороге именно в этот миг — случай:
	// снос дороги под ней ждёт такую машину, а не проваливается сразу
	private bool MustWait(ScriptAction action, float elapsed)
	{
		return action.Kind switch
		{
			"demolish_crossing" => CrossingBusy(),
			"guest_removal_confirm" => TrainAtAskedStation(),
			"crash" => action.Name == "track" && action.Guest && elapsed < action.AtSeconds + StandingCarWait
				&& CarOnOwnRoad(standing: true) == null,
			_ => false
		};
	}

	// Вода поднялась над дорогой: её заливает тот же метод, которым игра растекает воду, а разбивает машину сама игра
	// в следующем кадре, когда та поедет дальше
	private bool Flood(out string reason)
	{
		var world = Manager<WorldManager>.Current;
		foreach (Vehicle vehicle in LazyManager<VehicleManager>.Current.GetAll().ToList())
		{
			if (vehicle is not Car || !vehicle.CanWreck || vehicle.IsInDepot || vehicle.Velocity < 1f || vehicle.Company != Company.Current
				|| vehicle.FrontBound.Connection?.Track is not Road { IsBuilt: true } road)
			{
				continue;
			}
			var cell = new Xz(road.Position.X, road.Position.Z);
			if (world.GetHeight(cell) != road.Position.Y - 1)
			{
				// мост или насыпь: вода осталась бы внизу
				continue;
			}
			_actionTarget = $"vehicle:{vehicle.Id}";
			for (int x = 0; x < road.Size.X; x++)
			{
				for (int z = 0; z < road.Size.Z; z++)
				{
					for (int level = 0; level < FloodDepth; level++)
					{
						WaterSimulationSync.ApplyWaterFill(world, new Xz(cell.X + x, cell.Z + z), road.Position.Y - 1 + level);
					}
				}
			}
			reason = "ok";
			return true;
		}
		reason = "nobody_on_ground_road";
		return false;
	}

	private bool BlastUnder(string how, out string reason)
	{
		foreach (Vehicle vehicle in LazyManager<VehicleManager>.Current.GetAll().ToList())
		{
			if (vehicle.CanWreck && !vehicle.IsInDepot && !vehicle.Invulnerable && vehicle.Velocity > 1f && (how == "train" ? vehicle is Train : vehicle is Car))
			{
				Xyz center = Xyz.Round(vehicle.Units[0].BoxCollider.bounds.center);
				_actionTarget = $"vehicle:{vehicle.Id}";
				LazyManager<TNT>.Current.Explode(center, BlastRadius, true);
				reason = vehicle.IsWrecked ? "ok" : "blast_missed";
				return vehicle.IsWrecked;
			}
		}
		reason = "nobody_moving";
		return false;
	}

	// Машина встаёт поперёк рельсов последнего построенного переезда и глохнет: дальше её находит поезд
	private bool StallOnCrossing(out string reason)
	{
		Road road = _crossingCells.Count < 3 ? null : FindBuiltBuildingOf<Road>(_crossingCells[2], _ => true);
		if (road == null)
		{
			reason = "no_crossing_built_here";
			return false;
		}
		foreach (Vehicle vehicle in LazyManager<VehicleManager>.Current.GetAll().ToList())
		{
			if (vehicle is Car car && !car.IsWrecked && car.Units.Count > 0)
			{
				if (car.IsInDepot)
				{
					car.Depot.RemoveVehicle(car);
					VehicleSync.ClearDepot(car);
					car.gameObject.SetActive(true);
				}
				if (car.IsAttached)
				{
					car.Detach();
				}
				car.InvalidateUnitsCollection();
				car.Attach(new TrackPosition(road.GetConnection(0), 0.5f));
				car.SetIsEnabled(false);
				_actionTarget = $"vehicle:{car.Id}";
				reason = "ok";
				return true;
			}
		}
		reason = "no_car";
		return false;
	}

	private bool RemoveWreck(bool guest, out string reason)
	{
		foreach (Vehicle vehicle in LazyManager<VehicleManager>.Current.GetAll().ToList())
		{
			if (vehicle.IsWrecked && vehicle.Company == Company.Current)
			{
				_actionTarget = $"vehicle:{vehicle.Id}";
				VehicleWindow.ShowFor(vehicle).GetComponentInChildren<VehicleWindowHeaderView>(true).Remove();
				reason = guest ? "sent" : "ok";
				return true;
			}
		}
		reason = "no_wreck";
		return false;
	}
}
