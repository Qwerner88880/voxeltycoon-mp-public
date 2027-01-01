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
// на переезде перед поездом (crash name=crossing), и уборка обломков кнопкой окна (remove_wreck).
// Разбивает машины сама игра; самописец обеих сторон говорит, кто разбит и где лежит
public sealed partial class LiveTestScript
{
	private const float WreckListInterval = 10f;

	private const int BlastRadius = 2;

	private float _wreckListDueAt;

	private string _wreckList;

	private void TickWrecks(float elapsed)
	{
		var wrecked = new List<string>();
		foreach (Vehicle vehicle in LazyManager<VehicleManager>.Current.GetAll().ToList())
		{
			if (vehicle.IsWrecked)
			{
				Vector3 at = vehicle.Units[0].Transform.position;
				wrecked.Add($"{vehicle.Id}@{at.x:0},{at.y:0},{at.z:0}");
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
		MpLog.Info($"LIVETEST-WRECKS t={elapsed:0} role={LiveTest.Role} count={wrecked.Count} at={(wrecked.Count == 0 ? "-" : string.Join(";", wrecked))}");
	}

	private bool Crash(string how, bool guest, out string reason)
	{
		return how switch
		{
			"crossing" => StallOnCrossing(out reason),
			"track" => RemoveRoadUnder(guest, out reason),
			_ => BlastUnder(how, out reason)
		};
	}

	// Дорога исчезла из-под машины: у хоста машина разбивается. Гостю хост обязан отказать, как бульдозеру игры;
	// машину берём стоящую — едущая покинула бы кусок, пока просьба идёт
	private bool RemoveRoadUnder(bool guest, out string reason)
	{
		foreach (Vehicle vehicle in LazyManager<VehicleManager>.Current.GetAll().ToList())
		{
			if (vehicle is Car && vehicle.CanWreck && !vehicle.IsInDepot && guest == vehicle.Velocity < 0.05f && vehicle.Company == Company.Current
				&& vehicle.FrontBound.Connection?.Track is Road road && road.IsBuilt && road.Parent == null && road.Company == vehicle.Company)
			{
				_actionTarget = $"vehicle:{vehicle.Id}";
				road.Remove(true);
				reason = guest ? "sent" : vehicle.IsWrecked ? "ok" : "road_removed_vehicle_intact";
				return guest || vehicle.IsWrecked;
			}
		}
		reason = "nobody_on_own_road";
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
