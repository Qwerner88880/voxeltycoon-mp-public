using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Обработчики событий игры о парке и маршрутах. Подписывает и отписывает ModEntry; живёт вместе с ним.
internal sealed class RouteEvents
{
	private readonly HashSet<int> _knownRouteIds;

	private readonly Dictionary<int, int> _lastVehicleRouteIds = new();

	internal RouteEvents(HashSet<int> knownRouteIds)
	{
		_knownRouteIds = knownRouteIds;
	}

	private static NetSession Net => ModEntry.Net;

	private static bool ReplayingJournal => ModEntry.ReplayingJournal;

	internal void ForgetVehicleRoutes()
	{
		_lastVehicleRouteIds.Clear();
	}

	internal static void OnVehicleListChanged(Vehicle vehicle, VehicleManagerChangedEventType eventType)
	{
		// Раньше события сравнивались числами из декомпиляции (1 и 0) и были подписаны
		// как «покупка» и «продажа». В игре Bought = 0, Edited = 1, Removed = 2: авторство
		// клиентской покупки стиралось тем же событием Bought, а любая правка состава
		// переписывала автора на хоста.
		switch (eventType)
		{
			case VehicleManagerChangedEventType.Bought:
				// авторство ЛОКАЛЬНЫХ покупок; покупку клиента TryPurchaseVehicleForClient
				// записывает с актором ДО этого события — её не перезаписываем
				//. В реплее автор уже лежит в мете.
				if (!ReplayingJournal && vehicle != null && string.IsNullOrEmpty(AuthorshipRegistry.AuthorOfVehicle(vehicle.Id)))
				{
					AuthorshipRegistry.RecordVehicle(vehicle.Id, MpSettings.IdentityGuid);
				}
				break;
			case VehicleManagerChangedEventType.Edited:
				VehicleSync.SendLifecycleAdded(vehicle);
				break;
			case VehicleManagerChangedEventType.Removed:
				// продажа/удаление — авторство машины больше не нужно
				if (vehicle != null)
				{
					AuthorshipRegistry.ForgetVehicle(vehicle.Id);
				}
				break;
		}
	}

	internal void OnRouteCreated(VehicleRoute route)
	{
		_knownRouteIds.Add(route.Id);
		MpLog.Info($"Route event: created id={route.Id} '{route.Name}'");
		RouteSync.SendRoute(route, removed: false);
		if (Net != null && Net.IsActive && !Net.IsHost && !RouteSync.SuppressRouteEvents && !RouteSync.SuppressSendDuringApply)
		{
			RouteSync.ClientCreatedIds.Add(route.Id);
		}
		SendClientRouteEdit(route, null);
	}

	/// <summary>Клиент: маршрут создан/изменён/назначен игроком ЛОКАЛЬНО (игра сама заводит именованный
	/// маршрут, когда у машины набирается расписание). SendRoute на клиенте молчит, поэтому хост об
	/// этом не узнавал вовсе: у него машина оставалась с «личным расписанием» без маршрута, и
	/// остальные машины/игроки маршрута не видели. Отправляем снимок расписания машины хосту —
	/// хост заведёт свой маршрут (id хоста) и снимет локальный id у клиента.</summary>
	internal static void SendClientRouteEdit(VehicleRoute route, Vehicle vehicle)
	{
		try
		{
			var net = Net;
			if (net == null || !net.IsActive || net.IsHost || route == null || RouteSync.SuppressRouteEvents
				|| RouteSync.SuppressSendDuringApply)
			{
				return;
			}
			var target = vehicle;
			if (target == null)
			{
				var members = route.Vehicles;
				if (members == null || members.Count == 0)
				{
					return;
				}
				target = members[0];
			}
			if (target == null || target.Route == null)
			{
				return;
			}
			RouteEditSync.MarkDirty(target);
		}
		catch (Exception swallowed)
		{
			MpLog.WorldFault("ModEntry.SendClientRouteEdit", swallowed);
		}
	}

	internal void OnRouteSet(Vehicle vehicle, VehicleRoute route)
	{
		if (route != null)
		{
			MpLog.Info($"Route event: set id={route.Id} on vehicle {(vehicle != null ? vehicle.Id : (-1))}");
			if (vehicle != null)
			{
				try
				{
					_lastVehicleRouteIds[vehicle.Id] = route.Id;
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"ModEntry.OnRouteSet failed: {ex.Message}");
				}
			}
			RouteSync.SendRouteDebounced(route);
			SendClientRouteEdit(route, vehicle);
		}
		else if (vehicle != null
			&& vehicle.Route == null
			&& !RouteSync.SuppressRouteEvents
			&& _lastVehicleRouteIds.TryGetValue(vehicle.Id, out int previousRouteId))
		{
			// RouteSet(v,null) поднимается и при выходе из ЖИВОГО многоместного
			// маршрута: раньше tombstone «removed» сносил его у клиентов вместе с
			// задачами оставшихся машин. Живой маршрут — рассылаем
			// целиком (клиенты обновят состав), tombstone — только для мёртвого
			VehicleRoute liveRoute = null;
			try
			{
				var routeManager = LazyManager<VehicleRouteManager>.Current;
				liveRoute = routeManager?.FindById(previousRouteId);
			}
			catch (Exception exRoute)
			{
				MpLog.Dbg($"Route tombstone resolve: {exRoute.Message}");
			}
			if (liveRoute != null && liveRoute.Vehicles.Count > 0)
			{
				MpLog.Info(
					$"Route event: unset vehicle {vehicle.Id} from LIVE route {previousRouteId} — re-broadcast instead of tombstone");
				RouteSync.SendRouteDebounced(liveRoute);
			}
			else
			{
				MpLog.Info($"Route event: unset vehicle {vehicle.Id} from route {previousRouteId} (tombstone)");
				RouteSync.SendRouteById(previousRouteId, removed: true);
			}
		}
	}

	// Маршруты загруженного мира заносятся в известные, а составы — в
	// _lastVehicleRouteIds: иначе else-ветка OnRouteSet для машин из сейва
	// (UI-отвязка) молча пропускает и rebroadcast живого маршрута, и tombstone —
	// состав маршрута расходится с клиентами. События RouteSet при загрузке
	// приходят ДО подписки мода, поймать их иначе нельзя.
	internal void RememberExistingRoutes()
	{
		try
		{
			var routes = LazyManager<VehicleRouteManager>.Current.Routes;
			for (int i = 0; i < routes.Count; i++)
			{
				var route = routes[i];
				_knownRouteIds.Add(route.Id);
				var vehicles = route.Vehicles;
				if (vehicles == null)
				{
					continue;
				}
				for (int v = 0; v < vehicles.Count; v++)
				{
					var vehicle = vehicles[v];
					if (vehicle != null)
					{
						_lastVehicleRouteIds[vehicle.Id] = route.Id;
					}
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ModEntry.RememberExistingRoutes failed: {ex.Message}");
		}
	}
}
