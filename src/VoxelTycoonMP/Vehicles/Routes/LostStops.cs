using VoxelTycoon;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Остановка на снесённой станции или в снесённом депо. Игра держит её в маршруте и ждёт, что на этом месте
// построят новую. Самой постройки нет, поэтому в сообщении вместо неё идёт одно место — ссылка без ассета.
internal static class LostStops
{
	internal static bool Is(RouteTaskDto dto)
	{
		return dto?.Building is { AssetId: 0 };
	}

	internal static BuildingRefDto RefOf(VehicleDestinationLocation location)
	{
		return new BuildingRefDto
		{
			X = location.Position.X,
			Y = location.Position.Y,
			Z = location.Position.Z
		};
	}

	// Место берётся у машины той же компании, которая туда уже ездит: вместе с ним приходят и выбранные платформы,
	// а в чужой маршрут через такую ссылку не попасть
	internal static IVehicleDestination Find(RouteTaskDto dto, Vehicle vehicle)
	{
		var manager = LazyManager<VehicleDestinationLocationManager>.Current;
		var position = new Xyz(dto.Building.X, dto.Building.Y, dto.Building.Z);
		var locations = manager.GetAll();
		for (int i = 0; i < locations.Count; i++)
		{
			var location = locations[i];
			if (location.Position != position || location.VehicleType != vehicle.Type || location is VehicleStationLocation != (dto.Kind == 0))
			{
				continue;
			}
			var visitors = manager.GetServicedVehicles(location);
			for (int v = 0; v < visitors.Count; v++)
			{
				var found = visitors[v].Company == vehicle.Company ? DestinationAt(visitors[v], location) : null;
				if (found != null)
				{
					return found.Clone();
				}
			}
		}
		return null;
	}

	private static IVehicleDestination DestinationAt(Vehicle vehicle, VehicleDestinationLocation location)
	{
		var tasks = vehicle.Schedule.GetTasks();
		for (int i = 0; i < tasks.Count; i++)
		{
			if (tasks[i].Destination?.Location == location)
			{
				return tasks[i].Destination;
			}
		}
		return null;
	}
}
