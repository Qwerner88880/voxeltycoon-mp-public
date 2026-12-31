using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Маршруты: запись в сообщение, рассылка с хоста, применение у клиента (создание, изменение, удаление).
public class RouteSync
{
	private static readonly FieldInfo RouteIdField = typeof(VehicleRoute).GetField("<Id>k__BackingField",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo RouteColorField = typeof(VehicleRoute).GetField("<Color>k__BackingField",
		BindingFlags.Instance | BindingFlags.NonPublic);

	// забывается вместе с сетевой игрой: поле в State отдельно сбрасывать не нужно
	private sealed class State
	{
		public readonly Dictionary<int, List<RouteDto>> PendingRoutes = new();

		public readonly Dictionary<int, VehicleRoute> DebouncedRoutes = new();

		/// <summary>Клиент: id маршрутов, созданных игроком локально и ещё не подтверждённых хостом.</summary>
		public readonly HashSet<int> ClientCreatedIds = new();

		public bool SuppressSendDuringApply;

		public bool SuppressRouteEvents;

		public float LastRouteDebounceFlush;
	}

	private static readonly SessionData<State> Session = new();

	internal static HashSet<int> ClientCreatedIds => Session.Current.ClientCreatedIds;

	public static bool SuppressSendDuringApply
	{
		get => Session.Current.SuppressSendDuringApply;
		set => Session.Current.SuppressSendDuringApply = value;
	}

	public static bool SuppressRouteEvents
	{
		get => Session.Current.SuppressRouteEvents;
		set => Session.Current.SuppressRouteEvents = value;
	}

	private static readonly MethodInfo RaiseRouteChangedEventMethod = typeof(VehicleRouteManager).GetMethod("RaiseRouteChangedEvent",
		BindingFlags.Instance | BindingFlags.NonPublic);

	public static RouteDto CaptureRoute(VehicleRoute route)
	{
		try
		{
			if (route == null || route.IsDead)
			{
				return null;
			}
			if (route.Vehicles.Count == 0)
			{
				// пустой маршрут (0 машин): name-only DTO — иначе переименование пустого
				// маршрута не синхронизировалось ни в одну сторону; apply-сторона
				// применяет к существующему маршруту только имя/цвет
				return new RouteDto
				{
					Id = route.Id,
					Name = VoxelTycoonMP.Patches.VehicleNames.CanonicalizeRoute(route.Name),
					ColorR = route.Color.r,
					ColorG = route.Color.g,
					ColorB = route.Color.b,
					TraverseOrder = 0,
					Tasks = Array.Empty<RouteTaskDto>(),
					VehicleIds = Array.Empty<int>()
				};
			}
			var vehicle = route.Vehicles[0];
			var tasks = vehicle.Schedule.GetTasks();
			List<RouteTaskDto> taskDtos = null;
			for (int i = 0; i < tasks.Count; i++)
			{
				var taskDto = CaptureTask(tasks[i]);
				if (taskDto != null)
				{
					taskDtos ??= new List<RouteTaskDto>();
					taskDtos.Add(taskDto);
				}
			}
			return new RouteDto
			{
				Id = route.Id,
				Name = VoxelTycoonMP.Patches.VehicleNames.CanonicalizeRoute(route.Name),
				ColorR = route.Color.r,
				ColorG = route.Color.g,
				ColorB = route.Color.b,
				TraverseOrder = (int)vehicle.Schedule.TraverseOrder,
				TaskIndex = vehicle.Schedule.TaskIndex,
				TraverseOrderInversed = vehicle.Schedule.TraverseOrderInversed,
				Tasks = taskDtos?.ToArray(),
				VehicleIds = ConvertVehicleIds(route)
			};
		}
		catch (Exception ex)
		{
			MpLog.Error($"CaptureRoute failed: {ex.Message}");
			return null;
		}
	}

	private static int[] ConvertVehicleIds(VehicleRoute route)
	{
		var vehicles = route.Vehicles;
		int[] vehicleIds = new int[vehicles.Count];
		for (int i = 0; i < vehicles.Count; i++)
		{
			vehicleIds[i] = vehicles[i].Id;
		}
		return vehicleIds;
	}

	private static RouteTaskDto CaptureTask(RootTask task)
	{
		try
		{
			var stationTask = task as VehicleStationTask;
			if (stationTask != null)
			{
				var location = stationTask.Destination?.Location;
				if (location == null)
				{
					return null;
				}
				var station = location.VehicleStation;
				int[] platformIndexes = null;
				try
				{
					var selectedPlatformIndexes = station == null ? default : stationTask.Destination.GetSelectedPlatformIndexes();
					if (station != null && selectedPlatformIndexes.Count != station.Platforms.Length)
					{
						platformIndexes = selectedPlatformIndexes.ToArray();
					}
				}
				catch (Exception ex)
				{
					MpLog.WorldFault("RouteSync.CaptureTask: platforms", ex);
				}
				var taskDto = new RouteTaskDto
				{
					Kind = 0,
					Building = station == null ? LostStops.RefOf(location) : BuildCapture.RefOf(station),
					PlatformIndexes = platformIndexes,
					Behavior = (int)stationTask.Behavior
				};
				var subTasks = stationTask.GetSubTasks();
				if (subTasks.Count > 0)
				{
					taskDto.SubTasks = new RouteSubTaskDto[subTasks.Count];
					for (int i = 0; i < subTasks.Count; i++)
					{
						taskDto.SubTasks[i] = CaptureSubTask(subTasks[i]);
					}
				}
				return taskDto;
			}
			var depotTask = task as VehicleDepotTask;
			if (depotTask != null)
			{
				var depotLocation = depotTask.Destination?.Location;
				if (depotLocation == null)
				{
					return null;
				}
				var depot = depotLocation.Depot;
				return new RouteTaskDto
				{
					Kind = 1,
					Building = depot == null ? LostStops.RefOf(depotLocation) : BuildCapture.RefOf(depot),
					Behavior = (int)depotTask.Behavior
				};
			}
			return null;
		}
		catch (Exception ex)
		{
			MpLog.Error($"CaptureTask failed: {ex.Message}");
			return null;
		}
	}

	private static RouteSubTaskDto CaptureSubTask(SubTask subTask)
	{
		var subTaskDto = new RouteSubTaskDto();
		var loadTask = subTask as LoadTask;
		if (loadTask != null)
		{
			subTaskDto.Kind = 0;
			subTaskDto.LoadMode = (int)loadTask.LoadMode;
			CaptureUnitSelection(loadTask, subTaskDto);
		}
		else
		{
			var unloadTask = subTask as UnloadTask;
			if (unloadTask != null)
			{
				subTaskDto.Kind = 1;
				subTaskDto.UnloadMode = (int)unloadTask.UnloadMode;
				CaptureUnitSelection(unloadTask, subTaskDto);
			}
			else
			{
				var waitTask = subTask as WaitTask;
				if (waitTask != null)
				{
					subTaskDto.Kind = 2;
					subTaskDto.WaitDelay = waitTask.Delay;
				}
				else
				{
					var refitTask = subTask as RefitTask;
					if (refitTask != null)
					{
						subTaskDto.Kind = 3;
						subTaskDto.RefitItemId = refitTask.Item?.AssetId ?? 0;
						CaptureUnitSelection(refitTask, subTaskDto);
					}
				}
			}
		}
		return subTaskDto;
	}

	private static void CaptureUnitSelection(UnitsTask task, RouteSubTaskDto dto)
	{
		try
		{
			if (task.TargetAllUnits)
			{
				return;
			}
			var availableUnits = task.GetAvailableUnits();
			var targetUnits = task.GetTargetUnits();
			var unitIndexes = new List<int>();
			for (int i = 0; i < targetUnits.Count; i++)
			{
				int unitIndex = availableUnits.IndexOf(targetUnits[i]);
				if (unitIndex >= 0)
				{
					unitIndexes.Add(unitIndex);
				}
			}
			dto.UnitIndexes = unitIndexes.ToArray();
		}
		catch (Exception ex)
		{
			MpLog.Error($"CaptureUnitSelection failed: {ex.Message}");
		}
	}

	public static void SendRouteDebounced(VehicleRoute route)
	{
		if (route == null)
		{
			return;
		}
		// Буфер флашится только хостовым тиком (TickSessionSyncs → TickRouteDebounce,
		// host-only), а SendRoute не-хоста молчит: без гарда клиент копил бы записи
		// до Reset между сессиями, держа сильные ссылки на VehicleRoute с расписаниями
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || !net.IsHost)
		{
			return;
		}
		try
		{
			Session.Current.DebouncedRoutes[route.Id] = route;
			// Правка маршрута САМИМ хостом (UI/драйвер) не проходит op-поток и
			// общим путём не журналируется: без записи краш-восстановление
			// теряло маршрут, созданный после сейва (страж hostkill_journal).
			// Гостевой интент ставит маршрут из окна операции (CurrentOpSeq задан)
			// и уже записан общим путём — здесь пропускаем, иначе реплей применил
			// бы правку дважды. Снимок DTO берём сейчас: очередь дебаунса может
			// пережить дальнейшие правки того же маршрута.
			if (MpOpContext.CurrentOpSeq == 0 && !ModEntry.ReplayingJournal)
			{
				var dto = CaptureRoute(route);
				if (dto != null)
				{
					OperationStreams.BumpWorldSeq();
					var journalMsg = new NetMessage
					{
						Type = MsgType.RouteSyncMsg,
						Route = dto
					};
					Patches.TrackBuildSync.InjectWorldSeq(journalMsg, OperationStreams.WorldSeq);
					OpJournal.Append(OperationStreams.WorldSeq, MpJson.Serialize(journalMsg));
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.WorldFault("RouteSync.SendRouteDebounced", ex);
		}
	}

	public static void TickRouteDebounce()
	{
		try
		{
			if (Session.Current.DebouncedRoutes.Count == 0)
			{
				return;
			}
			float now = Time.unscaledTime;
			if (now - Session.Current.LastRouteDebounceFlush < 0.25f)
			{
				return;
			}
			Session.Current.LastRouteDebounceFlush = now;
			var debounced = Session.Current.DebouncedRoutes;
			foreach (var route in debounced.Values)
			{
				SendRoute(route, removed: false);
			}
			debounced.Clear();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"TickRouteDebounce: {ex.Message}");
		}
	}

	public static void SendRoute(VehicleRoute route, bool removed)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience())
			{
				return;
			}
			if (removed)
			{
				RouteOwnership.Forget(route.Id);
			}
			else if (RouteOwnership.RawOwnerOf(route.Id) == null)
			{
				string ownerGuid = null;
				if (CompanyRegistry.IsSeparate)
				{
					if (route.Vehicles.Count > 0)
					{
						var vehicle = route.Vehicles[0];
						if (vehicle.OrNull()?.Company != null)
						{
							ownerGuid = CompanyRegistry.ByGameId(vehicle.Company.Id)?.Guid;
						}
					}
				}
				RouteOwnership.Set(route.Id, ownerGuid ?? CompanyRegistry.MainRecord?.Guid, "host broadcast (vehicle owner)");
			}
			RouteDto routeDto;
			if (removed)
			{
				routeDto = new RouteDto
				{
					Id = route.Id,
					Removed = true
				};
			}
			else
			{
				routeDto = CaptureRoute(route);
				if (routeDto == null)
				{
					MpLog.Info(
						$"SendRoute: route {(route != null ? route.Id.ToString() : "null")} NOT sent "
							+ $"({(route == null ? "route null" : (route.IsDead ? "dead" : "capture failed"))})");
					return;
				}
			}
			string sentWhat = removed
				? $"removed {routeDto.Id}"
				: $"route {routeDto.Id} '{routeDto.Name}', tasks={routeDto.Tasks?.Length ?? 0}, "
					+ $"vehicles=[{string.Join(",", routeDto.VehicleIds ?? Array.Empty<int>())}]";
			MpLog.Info($"SendRoute: {sentWhat}");
			var message = new NetMessage
			{
				Type = MsgType.RouteSyncMsg,
				Route = routeDto
			};
			// Рассылка из окна применения клиентской команды — world-подтверждение, как
			// SendLifecycle: без OpSeq клиент применял RouteSyncMsg best-effort, и
			// NotePartialApply/DeferApply в ApplyRouteInner/ApplyRouteCore были мертвы —
			// неразрешимая задача молча оставляла клиента на старом расписании без resync.
			// Вне окна (события хоста, дебаунс-тик, снапшоны входа) Tag инертен — там кадр
			// остаётся обычной асинхронной рассылкой состояния, как и раньше.
			MpOpContext.Tag(message);
			net.Broadcast(MpJson.Serialize(message));
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendRoute failed: {ex.Message}");
		}
	}

	public static void SendRouteById(int routeId, bool removed)
	{
		try
		{
			var net = ModEntry.Net;
			// Tombstone маршрута в журнал НЕ пишем: вызовы здесь — каскад снятия
			// машины с маршрута и shutdown-чистка, а не удаление маршрута хостом
			// (пустой маршрут на хосте продолжает жить — tombstone адресован
			// только клиентам). Журналирование tombstone сносило маршрут при
			// реплее продажи (прогон hostkill_journal 20261211-235526).
			if (net != null && net.IsActive && net.IsHost && net.HasAudience())
			{
				// как в SendRoute: гард роли/аудитории первым, Forget — только на хосте.
				// OnRouteSet зовёт этот tombstone и на клиенте, а карта владения читается
				// только хостовыми проверками прав — клиентский вызов её не мутирует
				RouteOwnership.Forget(routeId);
				var message = new NetMessage
				{
					Type = MsgType.RouteSyncMsg,
					Route = new RouteDto
					{
						Id = routeId,
						Removed = true
					}
				};
				// tombstone из окна операции (RouteEditSync.ApplyToSharedRoute) — тоже
				// world-подтверждение; см. комментарий у Tag в SendRoute
				MpOpContext.Tag(message);
				net.Broadcast(MpJson.Serialize(message));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendRouteById failed: {ex.Message}");
		}
	}

	public static void SendAllRoutes(NetSession net)
	{
		try
		{
			var routes = LazyManager<VehicleRouteManager>.Current.Routes;
			for (int i = 0; i < routes.Count; i++)
			{
				if (!routes[i].IsDead && routes[i].Vehicles.Count > 0)
				{
					SendRoute(routes[i], removed: false);
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendAllRoutes failed: {ex.Message}");
		}
	}

	/// <summary>Хост: маршруты и личные расписания названных машин — одному гостю, у которого они разошлись.</summary>
	internal static void SendSchedulesTo(int peerKey, int[] vehicleIds)
	{
		var sentRoutes = new HashSet<int>();
		foreach (int vehicleId in vehicleIds)
		{
			var vehicle = FindVehicle(vehicleId);
			if (vehicle == null)
			{
				continue;
			}
			bool shared = vehicle.Route is { IsDead: false };
			if (shared && !sentRoutes.Add(vehicle.Route.Id))
			{
				continue;
			}
			var schedule = shared ? CaptureRoute(vehicle.Route) : RouteEditSync.CaptureSchedule(vehicle);
			if (schedule != null)
			{
				NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
				{
					Type = MsgType.RouteSyncMsg,
					Route = schedule
				}));
			}
		}
		MpLog.Info($"LINK-HEAL: schedules of [{string.Join(",", vehicleIds)}] sent to peer {peerKey}");
	}

	public static void ApplyRoute(RouteDto dto)
	{
		if (dto == null)
		{
			return;
		}
		// VT205-25: имя из снапшота (хост/реплей) не должно быть многомегабайтной
		// строкой — очищаем/ограничиваем на входе, покрывая и name-only, и Create.
		if (dto.Name != null)
		{
			dto.Name = NetText.CleanName(dto.Name);
		}
		// хост ответил по этому id — он больше не «локальный клиентский»
		ClientCreatedIds.Remove(dto.Id);
		bool suppressRouteEvents = SuppressRouteEvents;
		SuppressRouteEvents = true;
		try
		{
			ApplyRouteInner(dto);
		}
		finally
		{
			SuppressRouteEvents = suppressRouteEvents;
		}
	}

	private static void ApplyRouteInner(RouteDto dto)
	{
		try
		{
			if (dto.Id == 0)
			{
				if (dto.VehicleIds == null || dto.VehicleIds.Length == 0)
				{
					return;
				}
				var vehicle = FindVehicle(dto.VehicleIds[0]);
				if (vehicle == null)
				{
					MpLog.Info($"ApplyRoute: vehicle {dto.VehicleIds[0]} not found yet, deferring individual schedule");
					MpOpContext.DeferApply($"vehicle {dto.VehicleIds[0]} not spawned yet");
					DeferRoute(dto, dto.VehicleIds[0]);
					return;
				}
				dto.Tasks ??= Array.Empty<RouteTaskDto>();
				bool suppressSendDuringApply = SuppressSendDuringApply;
				SuppressSendDuringApply = true;
				try
				{
					// у хоста машина вне маршрутов: личное расписание, записанное в общий маршрут, досталось бы всем
					if (vehicle.Route is { IsDead: false } shared)
					{
						shared.Unset(vehicle);
					}
					// клиентский apply: нерезолв задачи = станции ещё нет локально —
					// НЕ молчаливый пропуск: у world-подтверждения (OpSeq≠0, SendRoute
					// тегирует) NotePartialApply уводит клиента в resync по зависимости;
					// вне подтверждения кадр асинхронный — доедет следующим снимком
					// (раньше результат игнорировался)
					if (!RouteEditSync.ReplaceSchedule(vehicle, dto))
					{
						MpOpContext.NotePartialApply("route schedule task unresolved on client apply");
					}
					return;
				}
				finally
				{
					SuppressSendDuringApply = suppressSendDuringApply;
				}
			}
			var routeManager = LazyManager<VehicleRouteManager>.Current;
			var route = FindRoute(routeManager, dto.Id);
			// любой новый кадр по этому маршруту (снимок, name-only, tombstone) отменяет
			// ждущие спавна копии того же маршрута — иначе заспавнившийся участник применил
			// бы устаревший состав (а после tombstone — воскресил бы удалённый маршрут)
			PurgePendingRoutes(dto.Id);
			if (dto.Removed)
			{
				if (route != null)
				{
					RemoveRouteClean(route, routeManager);
				}
			}
			else
			{
				if (dto.VehicleIds == null || dto.VehicleIds.Length == 0)
				{
					// name-only DTO (переименование/цвет маршрута без машин): применяем
					// имя и цвет к существующему маршруту — раньше такие DTO молча
					// выбрасывались, а цвет из CaptureRoute вовсе не применялся
					if (route != null)
					{
						bool prevSuppressRename = SuppressSendDuringApply;
						SuppressSendDuringApply = true;
						try
						{
							if (!string.IsNullOrEmpty(dto.Name))
							{
								route.Name = dto.Name;
							}
							try
							{
								// сеттер цвета приватный — той же рефлексией, что ApplyRouteCore
								RouteColorField?.SetValue(route, new Color(dto.ColorR, dto.ColorG, dto.ColorB));
							}
							catch (Exception exColor)
							{
								// цвет не записался — маршрут останется со старым, следующий снимок переприменит
								MpLog.Swallowed("RouteSync.ApplyRouteInner: route color set", exColor);
							}
						}
						finally
						{
							SuppressSendDuringApply = prevSuppressRename;
						}
					}
					return;
				}
				var templateVehicle = FindVehicle(dto.VehicleIds[0]);
				if (templateVehicle != null)
				{
					// участники [1..n], ещё не заспавненные на клиенте, тихо пропускаются в
					// AttachMissingVehicles/RebuildVehicleOrder: применяем маршрут с теми, кто
					// есть, но деферим повтор по каждому отсутствующему — спавн участника
					// переприменит DTO и доведёт состав (раньше ключом был только VehicleIds[0],
					// и состав оставался неполным до случайной следующей рассылки маршрута)
					List<int> missingMemberIds = null;
					for (int memberIndex = 1; memberIndex < dto.VehicleIds.Length; memberIndex++)
					{
						if (FindVehicle(dto.VehicleIds[memberIndex]) == null)
						{
							missingMemberIds ??= new List<int>();
							missingMemberIds.Add(dto.VehicleIds[memberIndex]);
						}
					}
					bool prevSuppressSend = SuppressSendDuringApply;
					SuppressSendDuringApply = true;
					try
					{
						ApplyRouteCore(dto, routeManager, templateVehicle, route);
					}
					finally
					{
						SuppressSendDuringApply = prevSuppressSend;
					}
					if (missingMemberIds != null)
					{
						MpLog.Info(
							$"ApplyRoute: route {dto.Id} applied without not-yet-spawned members "
								+ $"[{string.Join(",", missingMemberIds)}] — deferred until they spawn");
						for (int missingIndex = 0; missingIndex < missingMemberIds.Count; missingIndex++)
						{
							DeferRoute(dto, missingMemberIds[missingIndex]);
						}
					}
					return;
				}
				MpLog.Info($"ApplyRoute: template vehicle {dto.VehicleIds[0]} not found yet, deferring route {dto.Id}");
				MpOpContext.DeferApply($"template vehicle {dto.VehicleIds[0]} not spawned yet");
				DeferRoute(dto, dto.VehicleIds[0]);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyRoute failed: {ex}");
			MpOpContext.RejectApply($"route_apply_error: {ex.Message}");
		}
	}

	// Клиент: привести маршрут к DTO хоста — id/цвет, расписание первой машины, состав машин и их порядок.
	// stage — этап apply на момент сбоя. Игровой VehicleRoute.Set сам вызывает Schedule.Clean,
	// а у станционной задачи OnRemove снимает подзадачу без проверки IsStarted
	// («Can't Cancel while task is not started») и attach обрывается до CopyFrom — поэтому
	// перед каждым attach/detach ниже расписание чистится толерантно, а stage говорит,
	// на чём мир остановился
	private static void ApplyRouteCore(RouteDto dto, VehicleRouteManager routeManager, Vehicle vehicle, VehicleRoute existing)
	{
		string stage = "replace foreign-type route";
		try
		{
			MpLog.Info(
				$"ApplyRoute: route {dto.Id} '{dto.Name}', tasks={dto.Tasks?.Length ?? 0}, "
					+ $"vehicles=[{string.Join(",", dto.VehicleIds)}]{(existing != null ? ", updating in place" : ", creating new")}");
			// Коллизия id: маршрут, найденный по dto.Id, оказался чужого типа — FindById
			// возвращает и dead-stash трупы, а VehicleRoute.Set тип не проверяет, поэтому
			// переиспользование молча заводило машину из DTO в маршрут чужого типа.
			// Хост ту же проверку делает в RouteEditSync.ApplyToSharedRoute; у клиента
			// id маршрута обязан совпасть с хостовым (перезаписывается ниже), поэтому
			// чужой маршрут вычищаем как tombstone, а не только обнуляем ссылку —
			// иначе в менеджере остались бы два маршрута с одним id, и FindById
			// продолжал бы находить старый. Не вычистился (detach сбойнул) — следующий
			// кадр повторит попытку.
			if (existing != null && existing.VehicleType != vehicle.Type)
			{
				MpLog.Info(
					$"ApplyRoute: route {dto.Id} local '{existing.Name}' is {existing.VehicleType}, "
						+ $"host frame is {vehicle.Type} — replacing local route");
				RemoveRouteClean(existing, routeManager);
				existing = null;
			}
			stage = "create route";
			var route = existing ?? CreateFor(vehicle, string.IsNullOrEmpty(dto.Name) ? $"Route #{dto.Id}" : dto.Name, routeManager);
			TryAssignRouteIdAndColor(route, dto);
			if (existing != null && !string.IsNullOrEmpty(dto.Name) && existing.Name != dto.Name)
			{
				existing.Name = dto.Name;
			}
			stage = "attach template vehicle";
			if (route.Vehicles.Count == 0)
			{
				CleanScheduleTolerant(vehicle);
				VehicleRoute.Set(vehicle, route);
			}
			stage = "detach stale vehicles";
			DetachVehiclesNotIn(route, dto.VehicleIds);
			stage = "attach missing vehicles";
			AttachMissingVehicles(route, dto.VehicleIds);
			stage = "rebuild vehicle order";
			RebuildVehicleOrder(route, dto.VehicleIds);
			// Расписание пересобираем ПОСЛЕ смены состава и порядка: раньше писали его в
			// Vehicles[0] ДО отсоединений, и если DTO исключал первую машину, свежее
			// расписание гибло вместе с ней (Schedule.Clean при detach), а RebuildVehicleOrder
			// раздавал выжившим их СТАРЫЕ копии — клиент оставался на устаревшем расписании.
			// После Rebuild Vehicles[0] — первая машина DTO: пишем в неё. Но re-add в
			// RebuildVehicleOrder уже раздал участникам копию из dead-stash, а stash был
			// взят на teardown ПОСЛЕДНЕЙ машины — ещё ДО записи нового расписания, т.е.
			// со СТАРОЙ копией: без перепривязки все, кроме первой машины, исполняли бы
			// прежнее расписание и расходились с хостом.
			stage = "rebuild schedule";
			if (route.Vehicles.Count > 0)
			{
				if (!RebuildScheduleFromDto(route.Vehicles[0], dto))
				{
					// нерезолв задачи = станция/депо ещё не приехали: частичное применение,
					// как в ветке Id==0 — мир НЕ подтверждается как чистый (раньше задачи
					// молча терялись, и укороченное расписание считалось успешно применённым)
					MpOpContext.NotePartialApply("route schedule task unresolved on client apply (shared route)");
				}
				else
				{
					RedistributeScheduleToMembers(route);
				}
			}
			stage = "reapply task states";
			TaskStateSync.ReapplyAfterScheduleChange(route.Vehicles.Count > 0 ? route.Vehicles[0] : vehicle);
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyRouteCore failed at {stage}: {ex.Message}");
			// применение маршрута — часть world-подтверждения: молчаливый пропуск давал
			// «чистое» подтверждение при разошедшемся мире. Прежний defer-триггер по
			// «not added or is already removed» мёртв — это исключение гасит Finalizer
			// патча UnregisterVehicleServiced
			MpOpContext.NotePartialApply($"route_apply_core_error: {ex.Message}");
		}
	}

	// id/цвет маршрута — приватные поля игры; сбой записи не роняет весь apply:
	// следующий RouteSync переприменит по правильному id
	private static void TryAssignRouteIdAndColor(VehicleRoute route, RouteDto dto)
	{
		try
		{
			RouteIdField?.SetValue(route, dto.Id);
			RouteColorField?.SetValue(route, new Color(dto.ColorR, dto.ColorG, dto.ColorB));
		}
		catch (Exception ex)
		{
			MpLog.WorldFault("RouteSync.ApplyRouteCore: id/color set", ex);
		}
	}

	// Расписание маршрута хранит его первая машина: очищаем и собираем задачи из DTO заново.
	// false = среди задач есть неразрешимая (станция/депо не найдены) — расписание НЕ трогаем.
	private static bool RebuildScheduleFromDto(Vehicle firstVehicle, RouteDto dto)
	{
		var tasks = dto.Tasks;
		List<RootTask> rootTasks = null;
		if (tasks != null)
		{
			Building[] buildings = ResolveTaskBuildings(tasks);
			rootTasks = new List<RootTask>(tasks.Length);
			for (int i = 0; i < tasks.Length; i++)
			{
				var task = BuildTask(tasks[i], firstVehicle, buildings[i]);
				if (task == null && LostStops.Is(tasks[i]))
				{
					// снесённой станции здесь уже не помнят: когда на её месте построят новую, хост пришлёт маршрут снова
					continue;
				}
				if (task == null)
				{
					// собираем всё ДО замены: при нерезолве расписание остаётся прежним
					// целиком, а не укороченным
					MpLog.Info($"RebuildScheduleFromDto: task {i} of route {dto.Id} unresolved — schedule untouched");
					return false;
				}
				rootTasks.Add(task);
			}
		}
		ReplaceTasks(firstVehicle, rootTasks);
		firstVehicle.Schedule.TraverseOrder = (VehicleScheduleTraverseOrder)dto.TraverseOrder;
		RouteEditSync.RestoreSchedulePosition(firstVehicle, dto.TaskIndex, dto.TraverseOrderInversed);
		return true;
	}

	internal static void CleanScheduleTolerant(Vehicle vehicle)
	{
		ReplaceTasks(vehicle, null);
		vehicle.Schedule.TraverseOrder = VehicleScheduleTraverseOrder.Default;
	}

	// Новые задачи встают в расписание раньше, чем уходят старые. Станция помнит, какие машины к ней ездят, и
	// забывает машину вместе с последней её задачей. Станция без машин после сноса не ждёт замены: маршрут через
	// неё рвётся насовсем, даже если построить её снова.
	//
	// Гость: станционная подзадача бывает назначена, но ещё не стартована, и её отмена бросает исключение
	// («Can't Cancel while task is not started»). RemoveTask вынимает задачу из расписания ДО сбоя снятия,
	// поэтому после поимки исключения она в расписании уже не виснет
	internal static void ReplaceTasks(Vehicle vehicle, List<RootTask> replacement)
	{
		var schedule = vehicle.Schedule;
		var previous = schedule.GetTasks().ToList();
		var known = LazyManager<VehicleDestinationLocationManager>.Current.GetAll();
		for (int i = 0; replacement != null && i < replacement.Count; i++)
		{
			// место, забытое игрой, пока задачи ждали, в маршрут не возвращается: сохранение с ним не открыть
			if (known.Contains(replacement[i].Destination.Location))
			{
				// копия записывает машину на станцию заново: с тех пор как задачи собраны, машина могла с неё уйти
				schedule.AddTask(replacement[i].Clone(vehicle), null);
			}
		}
		ForgetUnstartedSubTasks(previous);
		for (int i = 0; i < previous.Count; i++)
		{
			var task = previous[i];
			try
			{
				schedule.RemoveTask(task);
			}
			catch (InvalidOperationException ex)
			{
				MpLog.Error($"RouteSync.ReplaceTasks: снятие {task.GetType().Name} сломалось ({ex.Message}), задача уже вынята из расписания");
			}
		}
		// место машины в новом расписании ставит вызывающий; без него — с начала, как после игрового Clean
		schedule.CopyTaskIndexFrom(0);
	}

	// Подзадача, которую гостю записал TaskStateSync.ApplySubTask, ещё не стартовала — на ней снятие рвётся
	private static void ForgetUnstartedSubTasks(List<RootTask> tasks)
	{
		for (int i = 0; i < tasks.Count; i++)
		{
			if (tasks[i] is VehicleStationTask stationTask)
			{
				TaskStateSync.ClearUnstartedCurrentSubTask(stationTask);
			}
		}
	}

	private static void DetachVehiclesNotIn(VehicleRoute vehicleRoute, int[] vehicleIds)
	{
		var wantedIds = new HashSet<int>();
		foreach (int vehicleId in vehicleIds)
		{
			wantedIds.Add(vehicleId);
		}
		for (int staleIndex = vehicleRoute.Vehicles.Count - 1; staleIndex >= 0; staleIndex--)
		{
			var stale = vehicleRoute.Vehicles[staleIndex];
			if (stale == null || !wantedIds.Contains(stale.Id))
			{
				try
				{
					// Как хост и игра: Unset отвязывает машину и оставляет ей расписание.
					// VehicleRoute.Set(v, null) ещё и чистил расписание — личная копия у
					// гостя пустела, а следующая правка гостя уносила прежние задачи на хост
					vehicleRoute.Unset(stale);
				}
				catch (Exception ex)
				{
					MpLog.WorldFault("RouteSync.ApplyRouteCore: VehicleRoute.Unset", ex);
				}
			}
		}
	}

	private static void AttachMissingVehicles(VehicleRoute vehicleRoute, int[] vehicleIds)
	{
		for (int i = 0; i < vehicleIds.Length; i++)
		{
			var toAttach = FindVehicle(vehicleIds[i]);
			if (toAttach != null && toAttach.Route != vehicleRoute)
			{
				try
				{
					CleanScheduleTolerant(toAttach);
					VehicleRoute.Set(toAttach, vehicleRoute);
				}
				catch (Exception ex)
				{
					// машина не доехала до маршрута до следующего снимка — игрок видит
					// неполный состав, ловушка должна быть слышна в логе
					MpLog.Error($"RouteSync.ApplyRouteCore: VehicleRoute.Set failed: {ex.Message}");
				}
			}
		}
	}

	// Порядок машин — строго по DTO: remove-then-reappend с конца списка
	// переиндексировал список под ногами и перемешивал [A,B,C,D]→[A,D,C,B].
	// Теперь: снять ВСЕХ с маршрута, затем добавить по порядку DTO.
	private static void RebuildVehicleOrder(VehicleRoute vehicleRoute, int[] orderedIds)
	{
		try
		{
			var vehicles = new List<Vehicle>();
			for (int idx = 0; idx < vehicleRoute.Vehicles.Count; idx++)
			{
				vehicles.Add(vehicleRoute.Vehicles[idx]);
			}
			if (IsInOrder(vehicles, orderedIds))
			{
				return;
			}
			for (int teardownIndex = vehicles.Count - 1; teardownIndex >= 0; teardownIndex--)
			{
				var attached = vehicles[teardownIndex];
				if (attached != null && attached.Route == vehicleRoute)
				{
					if (teardownIndex > 0)
					{
						CleanScheduleTolerant(attached);
					}
					else
					{
						// последняя уходит с расписанием: игра запоминает его в маршруте. Пустой маршрут забыл бы
						// остановку на снесённой станции, а с ней и место, где ждут новую
						ForgetUnstartedSubTasks(attached.Schedule.GetTasks().ToList());
					}
					VehicleRoute.Set(attached, null);
				}
			}
			for (int i = 0; i < orderedIds.Length; i++)
			{
				var ordered = FindVehicle(orderedIds[i]);
				if (ordered != null)
				{
					CleanScheduleTolerant(ordered);
					VehicleRoute.Set(ordered, vehicleRoute);
				}
			}
		}
		catch (Exception exOrder)
		{
			// клиент: порядок машин на маршруте; следующий снимок маршрутов перепривяжет
			MpLog.WorldFault("RouteSync.RebuildVehicleOrder", exOrder);
		}
	}

	private static bool IsInOrder(List<Vehicle> vehicles, int[] orderedIds)
	{
		int next = 0;
		foreach (int id in orderedIds)
		{
			if (FindVehicle(id) == null)
			{
				continue;
			}
			if (next == vehicles.Count || vehicles[next]?.Id != id)
			{
				return false;
			}
			next++;
		}
		return next == vehicles.Count;
	}

	// Свежее расписание записано только в Vehicles[0], а RebuildVehicleOrder раздал
	// участникам [1..n] копии из dead-stash — stash создаётся на teardown ПОСЛЕДНЕЙ
	// машины (VehicleRoute.Unset сташирует расписание снимаемой), т.е. ДО записи нового
	// расписания, и держит СТАРУЮ копию. Как хост после ReplaceSchedule
	// (RouteEditSync.RebindRouteMembers): перепривязываем остальных ПОСЛЕ записи свежего
	// расписания в Vehicles[0] — Set(null)+Set(route) копирует каждой участнику
	// расписание Vehicles[0], маршрут при этом не пустеет, новый dead-stash не
	// создаётся. CopyFrom сбрасывает TaskIndex в 0 — возвращаем каждой машине её индекс
	// из последнего состояния хоста, иначе участник уходит в начало расписания.
	private static void RedistributeScheduleToMembers(VehicleRoute route)
	{
		try
		{
			// снимок списка: Vehicles — обёртка над ЖИВЫМ списком, а Set(member, null)+
			// Set(member, route) удаляет участника из середины и дописывает в конец —
			// итерация по живому списку пропускала часть участников (на [V0..V3] V2
			// не перепривязывался вовсе). Хостовый аналог делает так же (RebindRouteMembers).
			var members = route.Vehicles.ToArray();
			for (int memberIndex = 1; memberIndex < members.Length; memberIndex++)
			{
				var member = members[memberIndex];
				if (member == null)
				{
					continue;
				}
				try
				{
					int taskIndex = member.Schedule.TaskIndex;
					bool inversed = member.Schedule.TraverseOrderInversed;
					CleanScheduleTolerant(member);
					VehicleRoute.Set(member, null);
					VehicleRoute.Set(member, route);
					RouteEditSync.RestoreSchedulePosition(member, taskIndex, inversed);
					TaskStateSync.ReapplyAfterScheduleChange(member);
				}
				catch (Exception exMember)
				{
					// участник остался на старом/пустом расписании до следующего снимка —
					// это расхождение мира, ловушка должна быть слышна в логе
					MpLog.Error($"RouteSync.RedistributeScheduleToMembers: member rebind failed: {exMember.Message}");
				}
			}
		}
		catch (Exception ex)
		{
			// клиент: раздача расписания участникам; следующий снимок маршрутов перепривяжет
			MpLog.WorldFault("RouteSync.RedistributeScheduleToMembers", ex);
		}
	}

	public static RouteTaskDto CaptureTaskPublic(RootTask task)
	{
		return CaptureTask(task);
	}

	public static RootTask BuildTaskPublic(RouteTaskDto dto, Vehicle vehicle, Building building)
	{
		return BuildTask(dto, vehicle, building);
	}

	// Постройки задач, разрешённые одним обходом мира и выровненные по задачам (null у
	// задачи без постройки). На каждую задачу приходился линейный поиск по всем зданиям,
	// а расписание рассылается каждому гостю
	internal static Building[] ResolveTaskBuildings(RouteTaskDto[] tasks)
	{
		if (tasks == null)
		{
			return new Building[0];
		}
		var references = new BuildingRefDto[tasks.Length];
		for (int i = 0; i < tasks.Length; i++)
		{
			references[i] = LostStops.Is(tasks[i]) ? null : tasks[i]?.Building;
		}
		return BuildCapture.FindByRefs(references);
	}

	public static void RaiseRouteChangedPublic(Vehicle vehicle, VehicleRoute route)
	{
		try
		{
			RaiseRouteChangedEventMethod?.Invoke(LazyManager<VehicleRouteManager>.Current, new object[] { vehicle, route });
		}
		catch (Exception ex)
		{
			MpLog.Error($"RaiseRouteChangedPublic failed: {ex.Message}");
		}
	}

	public static void OnVehicleSpawned(int vehicleId)
	{
		if (Session.Current.PendingRoutes.Count == 0 || !Session.Current.PendingRoutes.TryGetValue(vehicleId, out var pending))
		{
			return;
		}
		Session.Current.PendingRoutes.Remove(vehicleId);
		foreach (var route in pending)
		{
			MpLog.Info($"Route retry: applying pending route {route.Id} for spawned vehicle {vehicleId}");
			ApplyRoute(route);
		}
	}

	public static void OnVehicleRemoved(int vehicleId)
	{
		Session.Current.PendingRoutes.Remove(vehicleId);
	}

	private static void DeferRoute(RouteDto dto, int vehicleId)
	{
		if (!Session.Current.PendingRoutes.TryGetValue(vehicleId, out var pending))
		{
			pending = new List<RouteDto>();
			Session.Current.PendingRoutes[vehicleId] = pending;
		}
		pending.Add(dto);
	}

	// Ждущие спавна копии маршрута с данным id устарели (пришёл более новый кадр):
	// выкидываем их из всех ключей, пустые ключи убираем. Личные расписания
	// (Id == 0) под чистку не попадают никогда — id не совпадает.
	private static void PurgePendingRoutes(int routeId)
	{
		List<int> emptyKeys = null;
		foreach (var entry in Session.Current.PendingRoutes)
		{
			var pending = entry.Value;
			for (int dtoIndex = pending.Count - 1; dtoIndex >= 0; dtoIndex--)
			{
				if (pending[dtoIndex].Id == routeId)
				{
					pending.RemoveAt(dtoIndex);
				}
			}
			if (pending.Count == 0)
			{
				emptyKeys ??= new List<int>();
				emptyKeys.Add(entry.Key);
			}
		}
		if (emptyKeys == null)
		{
			return;
		}
		for (int keyIndex = 0; keyIndex < emptyKeys.Count; keyIndex++)
		{
			Session.Current.PendingRoutes.Remove(emptyKeys[keyIndex]);
		}
	}

	// building — постройка задачи, уже разрешённая по ссылке (ResolveTaskBuildings)
	private static RootTask BuildTask(RouteTaskDto dto, Vehicle vehicle, Building building)
	{
		try
		{
			if (dto.Kind == 0)
			{
				var station = building as VehicleStation;
				var stop = LostStops.Is(dto) ? LostStops.Find(dto, vehicle) as VehicleStationDestination
					: station == null || station.Location == null ? null : new VehicleStationDestination(station.Location, dto.PlatformIndexes);
				if (stop == null)
				{
					return null;
				}
				// Behavior приходит числом из сети: мусорному значению нет имени enum'а —
				// не кастим вслепую (как track_type в TrackSync.Bridges), задача «неразрешима»,
				// расписание не трогаем
				if (!Enum.IsDefined(typeof(VehicleStationTaskBehavior), dto.Behavior))
				{
					return null;
				}
				var stationTask = new VehicleStationTask(vehicle);
				stationTask.SetDestination(stop, false);
				stationTask.Behavior = (VehicleStationTaskBehavior)dto.Behavior;
				if (dto.SubTasks != null)
				{
					var subTasks = dto.SubTasks;
					for (int i = 0; i < subTasks.Length; i++)
					{
						var subTask = BuildSubTask(subTasks[i], stationTask);
						if (subTask != null)
						{
							stationTask.AddSubTask(subTask, null);
						}
					}
				}
				return stationTask;
			}
			if (dto.Kind == 1)
			{
				var depot = building as VehicleDepot;
				var stop = LostStops.Is(dto) ? LostStops.Find(dto, vehicle) as VehicleDepotDestination
					: depot == null || depot.Location == null ? null : new VehicleDepotDestination(depot.Location);
				if (stop == null)
				{
					return null;
				}
				// см. гард Behavior у станции: мусорное значение из DTO — задача «неразрешима»
				if (!Enum.IsDefined(typeof(VehicleDepotTaskBehavior), dto.Behavior))
				{
					return null;
				}
				var depotTask = new VehicleDepotTask(vehicle);
				depotTask.SetDestination(stop, false);
				depotTask.Behavior = (VehicleDepotTaskBehavior)dto.Behavior;
				return depotTask;
			}
			return null;
		}
		catch (Exception ex)
		{
			MpLog.Error($"BuildTask failed: {ex.Message}");
			return null;
		}
	}

	private static SubTask BuildSubTask(RouteSubTaskDto dto, VehicleStationTask parent)
	{
		try
		{
			SubTask subTask;
			switch (dto.Kind)
			{
				case 0:
					// LoadMode числом из сети: вне диапазона enum'а — пропускаем подзадачу,
					// как неизвестный Kind ниже (default), не кастим вслепую
					if (!Enum.IsDefined(typeof(TransferMode), dto.LoadMode))
					{
						return null;
					}
					subTask = new LoadTask(parent)
					{
						LoadMode = (TransferMode)dto.LoadMode
					};
					break;
				case 1:
					if (!Enum.IsDefined(typeof(TransferMode), dto.UnloadMode))
					{
						return null;
					}
					subTask = new UnloadTask(parent)
					{
						UnloadMode = (TransferMode)dto.UnloadMode
					};
					break;
				case 2:
					subTask = new WaitTask(parent)
					{
						Delay = dto.WaitDelay
					};
					break;
				case 3:
					{
						var refitTask = new RefitTask(parent);
						var refitItem = dto.RefitItemId != 0 ? Manager<AssetLibrary>.Current.TryGet<Item>(dto.RefitItemId) : null;
						if (refitItem != null)
						{
							refitTask.Item = refitItem;
						}
						subTask = refitTask;
						break;
					}
				default:
					return null;
			}
			var unitsTask = subTask as UnitsTask;
			if (unitsTask != null)
			{
				unitsTask.SetTargetUnitIndexes(dto.UnitIndexes != null ? new List<int>(dto.UnitIndexes) : null);
			}
			return subTask;
		}
		catch (Exception swallowed)
		{
			// подзадача не разобрана — возвращаем null и пропускаем её; снимок расписания доедет следующим ресинком
			MpLog.WorldFault("RouteSync.BuildSubTask", swallowed);
			return null;
		}
	}

	private static VehicleRoute FindRoute(VehicleRouteManager manager, int id)
	{
		try
		{
			return manager.FindById(id);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("RouteSync.FindRoute: manager.FindById", swallowed);
			return null;
		}
	}

	// Новый маршрут машину из прежнего не вычёркивает: она оставалась в списках обоих, и удаление прежнего
	// отвязывало её от нового
	internal static VehicleRoute CreateFor(Vehicle vehicle, string name, VehicleRouteManager manager)
	{
		vehicle.Route?.Unset(vehicle);
		return manager.Create(name, vehicle);
	}

	private static void RemoveRouteClean(VehicleRoute route, VehicleRouteManager manager)
	{
		try
		{
			for (int i = route.Vehicles.Count - 1; i >= 0; i--)
			{
				try
				{
					// Как хост и игра: Unset отвязывает машину и оставляет ей расписание.
					// VehicleRoute.Set(v, null) ещё и чистил расписание: при отвязке
					// последней машины хост его не трогал, гость стирал свою копию и
					// через секунду слал хосту пустое личное расписание — хост стирал
					// расписание и у себя. Если хост расписание правда убрал
					// («Удалить маршрут»), он пришлёт личный кадр машины
					route.Unset(route.Vehicles[i]);
				}
				catch (Exception ex)
				{
					// клиент: машина осталась привязанной — Remove пропустится (Error выше), следующий снимок маршрутов разрулит
					MpLog.WorldFault("RouteSync.RemoveRouteClean: detach vehicle", ex);
				}
			}
			if (route.Vehicles.Count > 0)
			{
				MpLog.Error("RemoveRouteClean: vehicles still assigned, skipping Remove");
			}
			else
			{
				manager.Remove(route);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"RemoveRouteClean failed: {ex.Message}");
		}
	}

	private static Vehicle FindVehicle(int id)
	{
		try
		{
			var trackUnit = LazyManager<TrackUnitManager>.Current.FindById(id);
			return trackUnit as Vehicle;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("RouteSync.FindVehicle", swallowed);
			return null;
		}
	}
}
