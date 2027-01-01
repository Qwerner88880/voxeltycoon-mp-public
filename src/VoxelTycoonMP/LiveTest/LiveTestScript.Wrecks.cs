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

	private bool Crash(string how, out string reason)
	{
		return how == "crossing" ? StallOnCrossing(out reason) : BlastUnder(how, out reason);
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
					typeof(VehicleDepot).GetMethod("ReleaseVehicleInternal", AnyMember).Invoke(car.Depot, new object[] { car });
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
