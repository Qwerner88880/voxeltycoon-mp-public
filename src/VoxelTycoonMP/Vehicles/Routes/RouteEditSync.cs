using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Правка расписания: клиент шлёт новое расписание, хост проверяет права и применяет к маршруту или машине.
public static class RouteEditSync
{
	// забывается вместе с сетевой игрой: поле в State отдельно сбрасывать не нужно
	private sealed class State
	{
		public readonly Dictionary<int, float> Dirty = new();
	}

	private static readonly SessionData<State> Session = new();

	private const float QuietSeconds = 1f;

	/// <summary>несработавшие dirty-записи не переживают разрыв сессии — иначе ID
	/// машин, переиспользованные в новой игре, получают чужие триггеры маршрута.
	/// ClientCreatedIds чистит собственный RouteSync.Reset.</summary>
	public static void Reset()
	{
		Session.Reset();
	}

	/// <summary>VT205-18: отклонённая хостом правка больше не должна уходить повторно:
	/// снимаем отложенные dirty-записи машин, которые сейчас получит канонический resync.</summary>
	public static void ForgetDirty(int[] vehicleIds)
	{
		if (vehicleIds == null)
		{
			return;
		}
		for (int i = 0; i < vehicleIds.Length; i++)
		{
			Session.Current.Dirty.Remove(vehicleIds[i]);
		}
	}

	/// <summary>VT205-18: какие машины нужно пересинхронизировать после Rejected-ack.
	/// Чистый разбор сообщения (без Unity-мира) — покрыт детерминированным тестом.
	/// Name-only RouteEditIntent (VehicleIds пуст) вернёт пустой массив; вызывающий
	/// доберёт машины локального маршрута по dto.Id.</summary>
	public static int[] ResyncVehicleIds(NetMessage msg)
	{
		if (msg == null)
		{
			return Array.Empty<int>();
		}
		if (msg.Type == MsgType.RouteUnlinkIntent)
		{
			return msg.VehicleId != 0 ? new[] { msg.VehicleId } : Array.Empty<int>();
		}
		if (msg.Type != MsgType.RouteEditIntent || msg.Route?.VehicleIds == null)
		{
			return Array.Empty<int>();
		}
		var ids = msg.Route.VehicleIds;
		List<int> valid = null;
		for (int i = 0; i < ids.Length; i++)
		{
			if (ids[i] == 0)
			{
				continue;
			}
			valid ??= new List<int>();
			if (!valid.Contains(ids[i]))
			{
				valid.Add(ids[i]);
			}
		}
		return valid?.ToArray() ?? Array.Empty<int>();
	}

	// Машины локального маршрута для name-only RouteEditIntent: своей снапшот-рассылки
	// по одному route id нет, а VehicleResyncRequest вернёт канонический RouteSyncMsg.
	public static int[] LocalRouteVehicleIds(int routeId)
	{
		if (routeId == 0)
		{
			return Array.Empty<int>();
		}
		var routes = LazyManager<VehicleRouteManager>.Current.Routes;
		for (int i = 0; i < routes.Count; i++)
		{
			var route = routes[i];
			if (route == null || route.Id != routeId)
			{
				continue;
			}
			var vehicles = route.Vehicles;
			int[] ids = new int[vehicles.Count];
			for (int v = 0; v < vehicles.Count; v++)
			{
				ids[v] = vehicles[v]?.Id ?? 0;
			}
			return ids;
		}
		return Array.Empty<int>();
	}

	// алиас только на чтение: флаг принадлежит RouteSync, и все apply-пути пишут его
	// напрямую у владельца (save/restore в finally) — сеттер-обёртка была бы мёртвым кодом
	private static bool SuppressLocalEdit => RouteSync.SuppressSendDuringApply;

	/// <summary>Правка расписания этой машины ещё не ушла хосту.</summary>
	internal static bool IsBeingEdited(int vehicleId)
	{
		return Session.Current.Dirty.ContainsKey(vehicleId);
	}

	public static void MarkDirty(Vehicle vehicle)
	{
		if (SuppressLocalEdit || vehicle == null)
		{
			return;
		}
		try
		{
			Session.Current.Dirty[vehicle.Id] = Time.unscaledTime + QuietSeconds;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"RouteEditSync.MarkDirty failed: {ex.Message}");
		}
	}

	public static void Update(NetSession net)
	{
		if (net == null || !net.IsActive || Session.Current.Dirty.Count == 0)
		{
			return;
		}
		List<int> ready = null;
		foreach (var dirty in Session.Current.Dirty)
		{
			if (Time.unscaledTime >= dirty.Value)
			{
				ready ??= new List<int>();
				ready.Add(dirty.Key);
			}
		}
		if (ready == null)
		{
			return;
		}
		foreach (int vehicleId in ready)
		{
			Session.Current.Dirty.Remove(vehicleId);
			try
			{
				var vehicle = FindVehicle(vehicleId);
				if (vehicle == null)
				{
					continue;
				}
				if (net.IsHost)
				{
					if (vehicle.Route != null)
					{
						// Правка свойств именованного маршрута самим хостом не поднимает
						// RouteChanged — игра меняет задачи без события, и гости не узнавали
						// о ней, пока их собственная правка не отменяла её старой копией.
						// Узнают полным кадром маршрута — тем же, что при добавлении остановки
						RouteSync.SendRouteDebounced(vehicle.Route);
						continue;
					}
					var captured = CaptureSchedule(vehicle);
					if (captured != null && net.HasAudience())
					{
						captured.Tasks ??= Array.Empty<RouteTaskDto>();
						MpLog.Info(
							$"Route edit: host broadcasting individual schedule of vehicle {vehicleId} (tasks={captured.Tasks.Length})");
						net.Broadcast(MpJson.Serialize(new NetMessage
						{
							Type = MsgType.RouteSyncMsg,
							Route = captured
						}));
					}
					continue;
				}
				if (!SessionController.CanSubmitCommands)
				{
					// не-Ready/грузящийся клиент команды не шлёт: тот же гард, что у name-only
					// отправителя этого типа (VehicleRoute_SetName_Patch) и общего гейта интентов —
					// WrapCommand отсекает только ClientFrozen (хост потерян), не readiness
					ModEntry.NotifyIntentBlocked();
					continue;
				}
				if (!Permissions.Check(Permissions.Vehicles, "mp_act_edit_routes"))
				{
					continue;
				}
				var schedule = CaptureSchedule(vehicle);
				if (schedule != null)
				{
					schedule.Tasks ??= Array.Empty<RouteTaskDto>();
					MpLog.Info(
						$"Route edit: sending schedule snapshot of vehicle {vehicleId} (route={schedule.Id}, "
							+ $"tasks={schedule.Tasks.Length}) to host");
					net.SendToHost(MpJson.Serialize(new NetMessage
					{
						Type = MsgType.RouteEditIntent,
						Route = schedule
					}));
				}
				else
				{
					MpLog.Info($"Route edit: snapshot of vehicle {vehicleId} came back empty, NOT sent");
				}
			}
			catch (Exception ex)
			{
				MpLog.Error($"RouteEditSync.Update failed: {ex.Message}");
			}
		}
	}

	public static RouteDto CaptureSchedule(Vehicle vehicle)
	{
		try
		{
			var route = vehicle.Route;
			var schedule = new RouteDto
			{
				Id = route?.Id ?? 0,
				Name = VoxelTycoonMP.Patches.VehicleNames.CanonicalizeRoute(route?.Name),
				ColorR = route?.Color.r ?? 0f,
				ColorG = route?.Color.g ?? 0f,
				ColorB = route?.Color.b ?? 0f,
				TraverseOrder = (int)vehicle.Schedule.TraverseOrder,
				TaskIndex = vehicle.Schedule.TaskIndex,
				TraverseOrderInversed = vehicle.Schedule.TraverseOrderInversed,
				VehicleIds = new int[] { vehicle.Id },
				ClientCreated = route != null && RouteSync.ClientCreatedIds.Contains(route.Id)
			};
			var capturedRoute = schedule;
			var tasks = vehicle.Schedule.GetTasks();
			List<RouteTaskDto> taskDtos = null;
			for (int i = 0; i < tasks.Count; i++)
			{
				var taskDto = CaptureTaskFor(tasks[i]);
				if (taskDto != null)
				{
					taskDtos ??= new List<RouteTaskDto>();
					taskDtos.Add(taskDto);
				}
			}
			capturedRoute.Tasks = taskDtos?.ToArray();
			return capturedRoute;
		}
		catch (Exception ex)
		{
			MpLog.Error($"CaptureSchedule failed: {ex.Message}");
			return null;
		}
	}

	private static RouteTaskDto CaptureTaskFor(RootTask task)
	{
		return RouteSync.CaptureTaskPublic(task);
	}

	private static Vehicle FindVehicle(int id)
	{
		return VehicleSync.FindVehiclePublic(id);
	}

	// Хост: name-only интент — переименование/цвет маршрута без машин. Владение
	// проверяется по владельцу маршрута (машин-членов нет), мутация — только имя.
	private static ApplyResult ApplyRenameOnly(RouteDto dto)
	{
		try
		{
			var routeManager = LazyManager<VehicleRouteManager>.Current;
			var existing = FindRouteOrNull(routeManager, dto.Id);
			if (existing == null || string.IsNullOrEmpty(dto.Name))
			{
				MpOpContext.Reject("route_rename_target_missing");
				return ApplyResult.Rejected;
			}
			if (!ModEntry.ReplayingJournal)
			{
				string ownerGuid = RouteOwnership.OwnerOf(existing.Id);
				var actor = MpOpContext.ActorCompany();
				if (CompanyRegistry.IsSeparate && !string.Equals(ownerGuid, actor?.Guid, StringComparison.Ordinal))
				{
					MpLog.Info($"OWNERSHIP-DENIED route rename: route {existing.Id} belongs to '{ownerGuid ?? "?"}'");
					MpOpContext.Reject("no_rights_other_company");
					return ApplyResult.Rejected;
				}
			}
			// VT205-09: имя маршрута не имеет инверсии — сбой после записи обязан
			// приводить к MpTaint, а не к «пустой Rollback == true».
			MutationJournal.NoteUncovered("route rename; not invertible");
			existing.Name = dto.Name;
			RouteSync.SendRouteDebounced(existing);
			return ApplyResult.Applied;
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyRenameOnly failed: {ex.Message}");
			MpOpContext.NotePartialApply($"route_rename_error: {ex.Message}");
			return ApplyResult.Applied;
		}
	}

	// Хост: правка расписания от клиента. Все отказы (права, неразрешимые задачи) — ДО мутаций;
	// после начала мутаций сбой репортится как частичное применение, а не как отказ.
	public static ApplyResult ApplyIntentOnHost(NetMessage msg)	{
		try
		{
			var dto = msg.Route;
			if (dto == null)
			{
				return ApplyResult.Rejected;
			}
			// VT205-25: имя маршрута из сети ограничиваем/чистим ДО любых мутаций
			// (new Route/переименование/журнал/рассылка). Слишком сырое — отказ.
			if (dto.Name != null)
			{
				if (!NetText.TryCleanName(dto.Name, out var cleanRouteName) && !ModEntry.ReplayingJournal)
				{
					MpLog.Info($"ROUTE-EDIT-DENIED: route name too long ({dto.Name.Length})");
					MpOpContext.Reject("rename_too_long");
					return ApplyResult.Rejected;
				}
				dto.Name = cleanRouteName;
			}
			if (dto.VehicleIds == null || dto.VehicleIds.Length == 0)
			{
				// name-only интент (переименование маршрута без машин): правка имени
				// существующего маршрута — раньше отвергался целиком, и rename пустого
				// маршрута молча откатывался у клиента
				return ApplyRenameOnly(dto);
			}
			dto.Tasks ??= Array.Empty<RouteTaskDto>();
			MpLog.Info($"Route edit intent: received route={dto.Id}, vehicle={dto.VehicleIds[0]}, tasks={dto.Tasks.Length}");
			var firstVehicle = FindVehicle(dto.VehicleIds[0]);
			if (firstVehicle == null)
			{
				MpLog.Error($"RouteEditIntent: vehicle not found {dto.VehicleIds[0]}");
				return ApplyResult.Rejected;
			}
			var actor = MpOpContext.ActorCompany();
			if (!OwnershipPolicy.CanModify(actor, firstVehicle))
			{
				MpLog.Info($"OWNERSHIP-DENIED route edit: vehicle {firstVehicle.Id} is foreign to actor '{actor?.Name ?? "<unresolved>"}'");
				MpOpContext.Reject(actor == null ? "no_company_assignment" : OwnershipPolicy.DenyReason(actor, firstVehicle));
				return ApplyResult.Rejected;
			}
			// companyRecord может быть null: CanModify(null, building) корректно отклонит
			// непубличные здания — пропускать цикл целиком нельзя
			if (CompanyRegistry.IsSeparate && !TaskBuildingsAllowed(dto, actor))
			{
				return ApplyResult.Rejected;
			}
			// ПРЕГЕЙТ ЗАДАЧ: расписание с несуществующей
			// станцией/депо отвергаем ДО каких-либо мутаций маршрута. Раньше
			// ReplaceSchedule молча проваливался уже ПОСЛЕ создания маршрута и
			// перепривязки машин, интент репортился успехом, а в ветке Id==0 хост
			// ещё и ретранслировал неприменённое расписание всем клиентам.
			// Построенное прегейтом дерево переиспользуется в ReplaceSchedule —
			// второй сборки на интент нет
			if (!TasksResolvable(dto, firstVehicle, out var rootTasks))
			{
				MpLog.Info("ROUTE-EDIT-DENIED: schedule task unresolved (station/depot missing) — rejecting before mutations");
				MpOpContext.Reject("route_tasks_unresolved");
				return ApplyResult.Rejected;
			}
			if (dto.Id != 0)
			{
				return ApplyToSharedRoute(dto, firstVehicle, actor, rootTasks);
			}
			return ApplyToOwnSchedule(dto, firstVehicle, rootTasks);
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyIntentOnHost failed: {ex}");
			// мутации маршрута уже могли произойти: репортим Rejected только ДО мутаций;
			// здесь — PartialApply (мир изменён, seq клиента сохранится, хост честно
			// сообщит о частичности вместо «отклонено» при применённом маршруте)
			MpOpContext.NotePartialApply($"route_edit_late_exception: {ex.Message}");
			return ApplyResult.Applied;
		}
	}

	// Раздельные компании: станции и депо из задач должны быть доступны актору.
	private static bool TaskBuildingsAllowed(RouteDto dto, CompanyRecord companyRecord)
	{
		var tasks = dto.Tasks;
		Building[] buildings = RouteSync.ResolveTaskBuildings(tasks);
		for (int i = 0; i < tasks.Length; i++)
		{
			if (tasks[i]?.Building == null)
			{
				continue;
			}
			try
			{
				var building = buildings[i];
				if (building == null || OwnershipPolicy.CanModify(companyRecord, building))
				{
					continue;
				}
				MpLog.Info(
					$"OWNERSHIP-DENIED route edit: station/depot {dto.Tasks[i].Building.X},{dto.Tasks[i].Building.Z} is foreign to "
						+ $"actor '{companyRecord?.Name ?? "<unresolved>"}'");
				MpOpContext.Reject(OwnershipPolicy.DenyReason(companyRecord, building));
				return false;
			}
			catch (Exception ex)
			{
				// fail-closed: сбой проверки задачи = отказ всего интента,
				// а не провал в применение непроверенной задачи
				MpLog.Error($"RouteEditSync ownership check failed — DENY task: {ex.Message}");
				MpOpContext.Reject("route_task_ownership_check_failed");
				return false;
			}
		}
		return true;
	}

	// Номер новому маршруту гость даёт сам, и у хоста под ним может стоять другой маршрут — его не трогаем.
	// Так бывает и с пустым: его последнюю машину продали, хост его хранит, гость уже удалил и занимает его номер
	// первым же новым. В раздельных компаниях у пустого нет владельца, и гость получал отказ на свой маршрут
	internal static bool IsNumberTaken(RouteDto dto, VehicleRoute found, Vehicle vehicle)
	{
		return dto.ClientCreated && found != null && !found.Vehicles.Contains(vehicle);
	}

	// Правка именованного маршрута (Id != 0): маршрут находится, либо машина переводится в
	// него, либо создаётся новый; затем расписание заменяется и остальные машины перепривязываются.
	// rootTasks — дерево, построенное прегейтом ApplyIntentOnHost для firstVehicle.
	private static ApplyResult ApplyToSharedRoute(RouteDto dto, Vehicle firstVehicle, CompanyRecord companyRecord, List<RootTask> rootTasks)
	{
		var routeManager = LazyManager<VehicleRouteManager>.Current;
	var sharedRoute = FindRouteOrNull(routeManager, dto.Id);
	bool idCollision = false;
	if (IsNumberTaken(dto, sharedRoute, firstVehicle))
		{
			MpLog.Info(
				$"ROUTE-ID-COLLISION: client-created id {dto.Id} matches host route '{sharedRoute.Name}' without vehicle "
					+ $"{firstVehicle.Id} — using a separate route");
			// живой id у клиентов остаётся, а занятый пустым маршрутом снимает tombstone ниже:
			// иначе ClientCreatedIds автора не очищался бы до Reset
			idCollision = !sharedRoute.IsDead;
			// вторая правка ушла раньше, чем гость узнал новый номер: маршрут у машины уже есть. Общий с другими
			// машинами маршрут новым быть не может
			sharedRoute = firstVehicle.Route?.Vehicles.Count == 1 ? firstVehicle.Route : null;
		}
		// реплей доверяет журналу: владение маршрута прошло до краха, актора в реестре нет —
		// отвергать правку существующего маршрута нулевым companyRecord в separate нельзя
		if (sharedRoute != null && !ModEntry.ReplayingJournal)
		{
			string routeOwnerGuid = RouteOwnership.OwnerOf(sharedRoute.Id);
			if (companyRecord == null || !string.Equals(routeOwnerGuid, companyRecord.Guid, StringComparison.Ordinal))
			{
				MpLog.Info(
					$"OWNERSHIP-DENIED route edit: route {sharedRoute.Id} belongs to "
						+ $"'{CompanyRegistry.ByGuid(routeOwnerGuid)?.Name ?? "?"}', actor '{companyRecord?.Name ?? "<unresolved>"}'");
				MpOpContext.Reject("no_rights_other_company");
				return ApplyResult.Rejected;
			}
		}
		// VT205-09: дальше начинаются необратимые мутации (VehicleRoute.Set/Create,
		// RouteOwnership.Set, tombstone, расписание). До первой из них помечаем журнал
		// неполным: любое исключение/частичный исход после неё → Rollback false → MpTaint.
		MutationJournal.NoteUncovered("route edit; route/schedule not invertible");
		if (sharedRoute != null && !sharedRoute.Vehicles.Contains(firstVehicle))
		{
			if (sharedRoute.VehicleType != firstVehicle.Type)
			{
				sharedRoute = null;
			}
			else
			{
				try
				{
					// Перевод машины в маршрут — не правка игрока (WithoutEditMarking).
					// Толерантная чистка до Set: игровой Set вызывает Schedule.Clean,
					// который на нестартовавшей подзадаче бросает и обрывает attach
					WithoutEditMarking(() =>
					{
						RouteSync.CleanScheduleTolerant(firstVehicle);
						VehicleRoute.Set(firstVehicle, sharedRoute);
					});
				}
				catch (Exception swallowed)
				{
					MpLog.WorldFault("RouteEditSync.ApplyToSharedRoute: VehicleRoute.Set", swallowed);
					sharedRoute = null;
				}
			}
		}
		if (sharedRoute == null)
		{
			// пустое имя нельзя передавать как null: конструктор VehicleRoute бросает
			// ArgumentException на IsNullOrEmpty — фолбэк, как в клиентском apply
			sharedRoute = RouteSync.CreateFor(firstVehicle, string.IsNullOrEmpty(dto.Name) ? $"Route #{dto.Id}" : dto.Name, routeManager);
			RouteOwnership.Set(sharedRoute.Id, ResolveRouteOwnerGuid(companyRecord), "client create");
			// tombstone — ТОЛЬКО для реально умершего id (dead-stash после выхода
			// последней машины: без tombstone он оставался у клиентов зомби-маршрутом
			// навсегда). При type-mismatch/сбое Set маршрут со старым id ЖИВ (быть
			// может, с другими машинами) — tombstone стирал бы существующий маршрут хоста
			// у всех клиентов. Dead-stash остаётся в Routes: живым считаем только не-IsDead
			var oldRouteById = FindRouteOrNull(routeManager, dto.Id);
			bool oldIdAlive = oldRouteById != null && !oldRouteById.IsDead;
			if (dto.Id != 0 && dto.Id != sharedRoute.Id && !idCollision && !oldIdAlive)
			{
				RouteSync.SendRouteById(dto.Id, removed: true);
			}
		}
		if (sharedRoute.Vehicles.Count == 0)
		{
			// VT205-09: сюда можно дойти уже после routeManager.Create/RouteOwnership.Set —
			// Rejected после мутации не откатывается общим путём. Честный partial, а
			// NoteUncovered выше переведёт его в MpTaint.
			MpOpContext.NotePartialApply("route_edit_failed");
			return ApplyResult.Applied;
		}
		// Расписание применяется к машине, ЧЕРЕЗ которую клиент правил маршрут (первая в
		// его VehicleIds — плановый набор ObjectVersions строится из неё). Раньше брали
		// Vehicles[0], которая на хосте могла быть ДРУГОЙ машиной (SlowUniqueAdd ставит
		// переведённую в конец списка): NoteTouched("S:W") выходил за плановый набор {S:V}
		// и успешно применённая правка резолвилась Failed (ack Rejected без записи журнала).
		var vehicle = firstVehicle;
		if (!sharedRoute.Vehicles.Contains(vehicle))
		{
			// защита от рассинхронизации выше (все ветки уже обеспечивают членство,
			// но при regress сюда нельзя падать PartialApply-ем). Задачи прегейта
			// привязаны к firstVehicle (RootTask держит Vehicle и расписание машины) —
			// для другой машины ReplaceSchedule строит дерево под неё заново
			vehicle = sharedRoute.Vehicles[0];
		}
		// после прегейта сбой маловероятен (гонки нет — метод синхронен),
		// но результат больше НЕ игнорируем: молчаливый успех при
		// неприменённом расписании — подтверждённый дефект
		bool scheduleApplied = vehicle == firstVehicle
			? ReplaceSchedule(vehicle, dto, rootTasks)
			: ReplaceSchedule(vehicle, dto);
		if (!scheduleApplied)
		{
			MpOpContext.NotePartialApply("route_schedule_unresolved_after_precheck");
			return ApplyResult.Applied;
		}
		SyncCanonicalScheduleHolder(sharedRoute, vehicle);
		RebindRouteMembers(sharedRoute);
		if (!string.IsNullOrEmpty(dto.Name))
		{
			sharedRoute.Name = dto.Name;
		}
		RouteSync.RaiseRouteChangedPublic(vehicle, sharedRoute);
		return ApplyResult.Applied;
	}

	// Маршрут уже в списке игры: пока работает его конструктор, там его ещё нет
	public static bool IsRegistered(VehicleRoute route)
	{
		return route != null && FindRouteOrNull(LazyManager<VehicleRouteManager>.Current, route.Id) == route;
	}

	// Маршрут по id или null. VehicleRouteManager.FindById на отсутствующем id бросает
	// ArgumentException, а отсутствие здесь — штатный случай: маршрут умер после выхода
	// последней машины, и ApplyToSharedRoute создаёт новый (со снятием старого id у клиентов).
	// Считать это сбоем применения нельзя: частичное применение откатывает операцию целиком.
	private static VehicleRoute FindRouteOrNull(VehicleRouteManager routeManager, int routeId)
	{
		var routes = routeManager.Routes;
		for (int i = 0; i < routes.Count; i++)
		{
			if (routes[i] != null && routes[i].Id == routeId)
			{
				return routes[i];
			}
		}
		return null;
	}

	// Перепривязка машин маршрута — не правка игрока: Clean внутри VehicleRoute.Set
	// помечал машину как правленную, и через секунду хост слал гостям второй полный
	// кадр только что применённой правки — гость пересобирал задачи и терял следующую
	// правку, которую его таймер ещё не снял. Результат правки гости получают кадром
	// из RaiseRouteChangedPublic
	private static void WithoutEditMarking(Action action)
	{
		bool suppressSendDuringApply = RouteSync.SuppressSendDuringApply;
		RouteSync.SuppressSendDuringApply = true;
		try
		{
			action();
		}
		finally
		{
			RouteSync.SuppressSendDuringApply = suppressSendDuringApply;
		}
	}

	// Остальные машины маршрута снимаются с него и ставятся обратно (события маршрута и
	// пометка правки на это время заглушены — WithoutEditMarking).
	// Позиция каждой машины в расписании (TaskIndex) сохраняется и восстанавливается —
	// CopyFrom при перепривязке сбрасывает её в 0, и член уходил бы в начало расписания.
	private static void RebindRouteMembers(VehicleRoute vehicleRoute)
	{
		try
		{
			bool suppressRouteEvents = RouteSync.SuppressRouteEvents;
			bool suppressSendDuringApply = RouteSync.SuppressSendDuringApply;
			RouteSync.SuppressRouteEvents = true;
			RouteSync.SuppressSendDuringApply = true;
			try
			{
				var vehicles = vehicleRoute.Vehicles.ToArray();
				for (int i = 1; i < vehicles.Length; i++)
				{
					try
					{
						int taskIndex = vehicles[i].Schedule.TaskIndex;
						bool inversed = vehicles[i].Schedule.TraverseOrderInversed;
						// та же защита, что и в клиентском apply: Clean внутри Set не должен
						// обрывать перепривязку на нестартовавшей подзадаче
						RouteSync.CleanScheduleTolerant(vehicles[i]);
						VehicleRoute.Set(vehicles[i], null);
						VehicleRoute.Set(vehicles[i], vehicleRoute);
						RestoreSchedulePosition(vehicles[i], taskIndex, inversed);
					}
					catch (Exception ex)
					{
						MpLog.Error($"ApplyIntentOnHost member rebuild failed: {ex.Message}");
						// VT205-09: член маршрута мог остаться снятым/неперевязанным —
						// молчаливый успех скрывал бы расхождение с клиентами.
						MpOpContext.NotePartialApply("route_edit_failed");
					}
				}
			}
			finally
			{
				RouteSync.SuppressRouteEvents = suppressRouteEvents;
				RouteSync.SuppressSendDuringApply = suppressSendDuringApply;
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyIntentOnHost members snapshot failed: {ex.Message}");
			MpOpContext.NotePartialApply("route_edit_failed");
		}
	}

	// Clean/CopyFrom сбрасывают позицию в расписании (TaskIndex и обратный обход), и машина
	// уходит в начало. Компенсирующий TaskStateSync.ReapplyAfterScheduleChange на хосте —
	// no-op (_latest наполняется только клиентским приёмником ApplyTaskStates), поэтому
	// позицию восстанавливаем явно, с clamp к новому числу задач. С 25.12 обход тоже
	// часть позиции: RemoveTask/MoveTask меняют и его.
	internal static void RestoreSchedulePosition(Vehicle vehicle, int taskIndex, bool inversed)
	{
		var tasks = vehicle.Schedule.GetTasks();
		vehicle.Schedule.CopyTaskIndexFrom(tasks.Count > 0 ? Mathf.Clamp(taskIndex, 0, tasks.Count - 1) : 0);
		var prop = TaskStateSync.ScheduleInversedProp;
		if (prop != null && prop.CanWrite)
		{
			prop.SetValue(vehicle.Schedule, tasks.Count > 0 && inversed);
		}
	}

	// Канонический держатель расписания маршрута — Vehicles[0]: его читает суррогат
	// VehicleRoute.Set (CopyFrom при перепривязке членов), CaptureRoute (рассылка
	// клиентам) и клиентский RebuildScheduleFromDto. ReplaceSchedule выше записал новое
	// расписание только в редактирующую машину: если она не Vehicles[0], без этого
	// копирования RebindRouteMembers тут же затирал его (Schedule.Clean при detach) и
	// раздавал всем членам СТАРОЕ расписание держателя, а CaptureRoute уносил СТАРОЕ
	// клиентам — правка молча терялась при ack Ok. CopyFrom клонирует задачи под
	// держателя — тот же механизм, что у самой игры при перепривязке члена маршрута;
	// NoteTouched("S:holder") не звём: плановый набор операции построен из
	// редактирующей машины, лишний NoteTouched резолвил бы успех в Failed.
	private static void SyncCanonicalScheduleHolder(VehicleRoute route, Vehicle edited)
	{
		try
		{
			var holder = route.Vehicles[0];
			if (holder == edited)
			{
				return;
			}
			bool suppressSendDuringApply = RouteSync.SuppressSendDuringApply;
			RouteSync.SuppressSendDuringApply = true;
			try
			{
				// Clean ниже сбрасывает TaskIndex держателя — сохраняем его позицию
				int holderTaskIndex = holder.Schedule.TaskIndex;
				bool holderInversed = holder.Schedule.TraverseOrderInversed;
				// VT205-09: известный сбой Schedule.Clean на нестартовавшей подзадаче
				// (TryCancelCurrentSubTask/Cancel) — чистим терпимо, как на клиенте.
				RouteSync.CleanScheduleTolerant(holder);
				holder.Schedule.CopyFrom(edited.Schedule.GetTasks().ToList(), edited.Schedule.TraverseOrder);
				RestoreSchedulePosition(holder, holderTaskIndex, holderInversed);
			}
			finally
			{
				RouteSync.SuppressSendDuringApply = suppressSendDuringApply;
			}
			TaskStateSync.ReapplyAfterScheduleChange(holder);
		}
		catch (Exception ex)
		{
			// мутации маршрута уже произошли: молчаливый успех при рассинхронизированном
			// каноническом расписании — та же тихая потеря правки, репортим частичность
			MpLog.Error($"SyncCanonicalScheduleHolder failed: {ex.Message}");
			MpOpContext.NotePartialApply("route_canonical_schedule_copy_failed");
		}
	}

	// Правка личного расписания машины (Id == 0): заменить и разослать клиентам.
	// rootTasks — дерево, построенное прегейтом ApplyIntentOnHost для firstVehicle.
	private static ApplyResult ApplyToOwnSchedule(RouteDto dto, Vehicle firstVehicle, List<RootTask> rootTasks)
	{
		if (!ReplaceSchedule(firstVehicle, dto, rootTasks))
		{
			// неприменённое расписание НЕ ретранслируем клиентам как успех
			MpOpContext.NotePartialApply("route_schedule_unresolved_after_precheck");
			return ApplyResult.Applied;
		}
		var net = ModEntry.Net;
		if (net != null && net.IsActive && net.HasAudience())
		{
			dto.Name = null;
			var message = new NetMessage
			{
				Type = MsgType.RouteSyncMsg,
				Route = dto
			};
			// применяется внутри окна операции (ApplyIntentOnHost): с OpSeq клиент видит
			// кадр как world-подтверждение — иначе NotePartialApply пути применения
			// личных расписаний (RouteSync.ApplyRouteInner, Id==0) мёртв; см. 091-F1
			// и тот же паттерн в RouteSync.SendRoute
			MpOpContext.Tag(message);
			net.Broadcast(MpJson.Serialize(message));
		}
		return ApplyResult.Applied;
	}

	/// <summary>Прегейт: строит дерево задач из DTO (станции/депо должны существовать)
	/// и отдаёт его НАРУЖУ для повторного использования в ReplaceSchedule — задачи
	/// строятся один раз на интент, а не дважды (прегейт + пересборка в apply).
	/// false (в т.ч. null-элемент массива или TraverseOrder вне диапазона enum'а —
	/// fail-closed, как неразрешимая станция) ⇒ интент отвергаем до мутаций маршрута.
	/// Построенные задачи привязаны к vehicle
	/// (RootTask держит Vehicle и расписание машины) — применять их можно только к ней.</summary>
	private static bool TasksResolvable(RouteDto dto, Vehicle vehicle, out List<RootTask> rootTasks)
	{
		// TraverseOrder приходит числом из сети: мусорному значению нет имени enum'а —
		// не кастим вслепую (тот же гард, что у Behavior задач в RouteSync.BuildTask):
		// весь DTO считаем «неразрешимым» — хост отвергнет интент до мутаций, а клиентский
		// apply через публичную обёртку не тронет расписание
		if (!Enum.IsDefined(typeof(VehicleScheduleTraverseOrder), dto.TraverseOrder))
		{
			MpLog.Info($"ROUTE-EDIT-DENIED: traverse order {dto.TraverseOrder} is outside the enum — treating DTO as unresolved");
			rootTasks = null;
			return false;
		}
		rootTasks = new List<RootTask>();
		try
		{
			var tasks = dto.Tasks;
			Building[] buildings = RouteSync.ResolveTaskBuildings(tasks);
			for (int i = 0; i < tasks.Length; i++)
			{
				var task = tasks[i] == null ? null : RouteSync.BuildTaskPublic(tasks[i], vehicle, buildings[i]);
				if (task == null && !ModEntry.HostApplySide && LostStops.Is(tasks[i]))
				{
					// гость без этой остановки обойдётся до следующей рассылки маршрута; хост такую правку отклоняет,
					// иначе остановка пропала бы у всех
					continue;
				}
				if (task == null)
				{
					rootTasks = null;
					return false;
				}
				rootTasks.Add(task);
			}
			return true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"TasksResolvable failed: {ex.Message}");
			rootTasks = null;
			return false;
		}
	}

	/// <summary>Владелец нового маршрута — компания доверенного актора операции
	/// (живой пир или заголовок журнальной записи). Без актора — null, без подмены
	/// на компанию хоста.</summary>
	private static string ResolveRouteOwnerGuid(CompanyRecord actorRecord)
	{
		return actorRecord?.Guid;
	}

	public static bool ReplaceSchedule(Vehicle vehicle, RouteDto dto)
	{
		if (!TasksResolvable(dto, vehicle, out var rootTasks))
		{
			MpLog.Error("ReplaceSchedule: task unresolved (station/depot not found), ABORTING without touching schedule");
			return false;
		}
		return ReplaceSchedule(vehicle, dto, rootTasks);
	}

	// Ядро ReplaceSchedule: применяет ЗАРАНЕЕ построенное дерево (TasksResolvable) —
	// прегейтом хоста или публичной обёрткой выше; второй сборки на применение нет.
	private static bool ReplaceSchedule(Vehicle vehicle, RouteDto dto, List<RootTask> rootTasks)
	{
		try
		{
			bool suppressSendDuringApply = RouteSync.SuppressSendDuringApply;
			RouteSync.SuppressSendDuringApply = true;
			try
			{
				// VT205-09: Schedule.Clean бросает на назначенной нестартовавшей
				// подзадаче (TryCancelCurrentSubTask → Cancel). Терпимая чистка
				// снимает такие подзадачи и не оставляет расписание полупустым.
				MutationJournal.NoteUncovered("route schedule; not invertible");
				RouteSync.ReplaceTasks(vehicle, rootTasks);
				// мусорный int из сети отсечён прегейтом TasksResolvable — сюда доходит только значение enum'а
				vehicle.Schedule.TraverseOrder = (VehicleScheduleTraverseOrder)dto.TraverseOrder;
				// Новый TaskIndex/Inversed из DTO — результат игры на стороне автора правки
				// (RemoveTask/MoveTask уже пересчитали позицию). Свою старую позицию хоста
				// не восстанавливаем: иначе после удаления A перед текущей B машина прыгала на C.
				RestoreSchedulePosition(vehicle, dto.TaskIndex, dto.TraverseOrderInversed);
			}
			finally
			{
				RouteSync.SuppressSendDuringApply = suppressSendDuringApply;
			}
			TaskStateSync.ReapplyAfterScheduleChange(vehicle);
			MpOpContext.NoteTouched($"S:{vehicle.Id}");
			return true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"ReplaceSchedule failed: {ex}");
			return false;
		}
	}
}
