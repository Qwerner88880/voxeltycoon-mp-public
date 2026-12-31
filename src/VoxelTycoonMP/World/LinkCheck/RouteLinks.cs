using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

/// <summary>Маршруты и личные расписания: участок — машина. Где машина сейчас и какую остановку выполняет,
/// шлют другие сообщения, здесь только сам список остановок.</summary>
internal sealed class RouteLinks : LinkKind
{
	private const ulong Seed = 23;

	internal override string Name => "rte";

	internal override string Title => "маршруты";

	internal override bool Urgent => true;

	internal override bool ByVehicle => true;

	internal override bool Scan(LinkDigest digest)
	{
		var vehicles = VehicleSync.AllVehicles();
		if (VehicleSync.AllVehiclesBroken)
		{
			return false;
		}
		foreach (var vehicle in vehicles)
		{
			if (!VehicleDrafts.IsGuestDraft(vehicle.Id) && vehicle.IsBought && vehicle.Schedule != null)
			{
				digest.Add(vehicle.Id, HashOf(vehicle));
			}
		}
		return true;
	}

	// Выбор вагонов и платформ сверяем только у первой машины маршрута: остальным игра раздаёт копию её
	// расписания, и у машин с другим составом выбор вагонов законно свой
	private static ulong HashOf(Vehicle vehicle)
	{
		ulong hash = Seed;
		int place = 0;
		if (vehicle.Route is { IsDead: false } route)
		{
			place = route.Vehicles.IndexOf(vehicle);
			hash = LinkDigest.Chain(hash, route.Id);
			hash = LinkDigest.Chain(hash, place);
			hash = LinkDigest.Chain(hash, HashOf(NetText.CleanName(VehicleNames.CanonicalizeRoute(route.Name))));
			hash = LinkDigest.Chain(hash, HashOf(route.Color));
		}
		var tasks = vehicle.Schedule.GetTasks();
		var stops = new List<RouteTaskDto>(tasks.Count);
		for (int i = 0; i < tasks.Count; i++)
		{
			stops.Add(RouteSync.CaptureTaskPublic(tasks[i]));
		}
		return StopsDigest.Of(hash, (int)vehicle.Schedule.TraverseOrder, stops, detailed: place == 0);
	}

	private static long HashOf(string text)
	{
		return unchecked((long)PositionBinary.Fnv1a(text));
	}

	private static int HashOf(Color color)
	{
		return Mathf.RoundToInt(color.r * 255f) << 16 | Mathf.RoundToInt(color.g * 255f) << 8 | Mathf.RoundToInt(color.b * 255f);
	}
}
