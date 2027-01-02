using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Audio;
using VoxelTycoon.Notifications;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

// Клиент: Handle/Fleet, спавн/удаление, депо-членство, attach/detach.
public partial class VehicleSync
{
	private static readonly FieldInfo VelocityField = typeof(Vehicle).GetField("_velocity", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo RawVelocityField = typeof(Vehicle).GetField("_rawVelocity",
		BindingFlags.Instance | BindingFlags.NonPublic);

	public void Handle(NetMessage msg)
	{
		switch (msg.Type)
		{
			case MsgType.VehicleLifecycle:
				if (msg.VehicleRemoved)
				{
					// Реплей журнальной продажи на хосте: клиентский RemoveVehicle
					// оставлял сиротский юнит состава (autosave падал NRE в
					// VehicleConsist.Write) — продажа обязана идти игровым путём
					// SellVehicle (полная уборка + возврат денег владельцу), как
					// живая продажа хоста. Фолбэк на RemoveVehicle — если машины
					// уже нет в депо (уехала/бита к моменту реплея).
					// Без проверки IsHost: в момент реплея сессия хоста ещё не поднята
					// (IsHost не выставлен) — проверка давала ложно-клиентский путь.
					if (ModEntry.ReplayingJournal && msg.Vehicle != null)
					{
						SellVehicleForReplay(msg.Vehicle.Id);
					}
					else
					{
						RemoveVehicle(msg.Vehicle);
					}
				}
				else
				{
					SpawnVehicle(msg.Vehicle);
				}
				break;
			case MsgType.VehicleDepotMembership:
				ApplyDepotMembership(msg);
				break;
			case MsgType.VehicleAttach:
				if (msg.VehicleAttach)
				{
					ApplyAttach(msg.VehiclePosition);
				}
				else
				{
					ApplyDetach(msg.Vehicle);
				}
				break;
			case MsgType.VehicleFleet:
				HandleFleet(msg);
				break;
			case MsgType.VehicleTaskState:
				TaskStateSync.ApplyTaskStates(msg);
				break;
			case MsgType.VehicleStatsSync:
				TaskStateSync.ApplyStats(msg);
				break;
		}
	}

	private static void SetVehicleVelocity(Vehicle vehicle, float internalVelocity)
	{
		try
		{
			float velocity = Mathf.Max(internalVelocity, 0f);
			if (VelocityField != null)
			{
				VelocityField.SetValue(vehicle, velocity);
			}
			if (RawVelocityField != null)
			{
				RawVelocityField.SetValue(vehicle, velocity);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"VehicleSync.SetVehicleVelocity failed: {ex.Message}");
		}
	}

	private static void SetClientCurrentTask(Vehicle vehicle)
	{
		TaskStateSync.EnsureCurrentTask(vehicle);
	}

	// Клиент: машина пришла от хоста. Новая — создать; уже существующую с другим составом
	// или именем — пересоздать из DTO и вернуть туда, где она была (на путь или в депо).
	// Та же машина остаётся как есть: так приходит заезд в депо и повтор при раздаче полного
	// состояния, а пересоздание стирало у гостя маршрут и состояния задач машины
	private void SpawnVehicle(VehicleDto dto)
	{
		if (dto == null)
		{
			return;
		}
		MpLog.Info($"VEHTRACE RX lifecycle {Describe(dto)}");
		try
		{
			var found = FindVehicle(dto.Id);
			if (found != null && DescribesSameVehicle(found, dto))
			{
				MpLog.Dbg($"VEHTRACE lifecycle ADD id={dto.Id}: the vehicle is the same, keeping it");
				return;
			}
			if (found != null && SameExceptLabels(CaptureVehicle(found), dto))
			{
				ApplyLabels(found, dto);
				return;
			}
			if (found != null)
			{
				RespawnExisting(dto, found);
			}
			else if (SpawnFresh(dto))
			{
				// спавн мог завершиться позже пришедшего membership депо (M-84)
				ApplyPendingDepotMembership(dto.Id);
			}
			else
			{
				MpOpContext.DeferApply($"spawn failed for {dto.Id}");
			}
		}
		catch (Exception ex)
		{
			ComplainOnce(dto.Id, $"SpawnVehicle failed: {ex.Message}");
			MpOpContext.DeferApply($"spawn failed for {dto.Id}");
		}
	}

	// та же машина у гостя, что в сообщении: имя, компания, время покупки и состав совпадают
	private static bool DescribesSameVehicle(Vehicle existing, VehicleDto dto)
	{
		var current = CaptureVehicle(existing);
		return SameExceptLabels(current, dto) && string.Equals(current.Name, dto.Name, StringComparison.Ordinal)
			&& current.ServiceFrequency == dto.ServiceFrequency;
	}

	// имя и частота обслуживания: ради них машину не пересоздают
	private static void ApplyLabels(Vehicle vehicle, VehicleDto dto)
	{
		// VT205-25: имя из снапшота ограничено/очищено на входе
		string name = NetText.CleanName(dto.Name ?? string.Empty);
		if (name.Length > 0)
		{
			vehicle.Name = name;
		}
		vehicle.ServiceFrequency = (VehicleServiceFrequency)dto.ServiceFrequency;
	}

	private static bool SameExceptLabels(VehicleDto current, VehicleDto dto)
	{
		return current != null
			&& current.IsTrain == dto.IsTrain
			&& current.CompanyId == dto.CompanyId
			&& Math.Abs(current.BuyTime - dto.BuyTime) <= SameBuyTimeSeconds
			&& SameConsist(current.Consist, dto.Consist);
	}

	// составы равны, когда в них поровну мест и на каждом — тот же рецепт, ливрея, разворот
	// и груз
	internal static bool SameConsist(VehicleConsistItemDto[] current, VehicleConsistItemDto[] incoming)
	{
		int count = current?.Length ?? 0;
		if (count != (incoming?.Length ?? 0))
		{
			return false;
		}
		for (int i = 0; i < count; i++)
		{
			var here = current[i];
			var there = incoming[i];
			if (here.RecipeId != there.RecipeId || here.Flipped != there.Flipped
				|| here.StorageItemId != there.StorageItemId
				|| !string.Equals(here.Livery, there.Livery, StringComparison.Ordinal))
			{
				return false;
			}
		}
		return true;
	}

	// время покупки проходит через сеть как число одинарной точности: расхождение в четвёртом
	// знаке — не другая машина
	private const float SameBuyTimeSeconds = 0.01f;

	private void RespawnExisting(VehicleDto dto, Vehicle existing)
	{
		VehiclePositionDto savedPosition = null;
		VehicleDepot depot = null;
		// маршрут и расписание живут в самой машине: хост после правки состава их не повторяет
		var schedule = existing.Route != null ? RouteSync.CaptureRoute(existing.Route) : RouteEditSync.CaptureSchedule(existing);
		try
		{
			depot = existing.Depot;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"VehicleSync.RespawnExisting failed: {ex.Message}");
		}
		if (existing.IsAttached)
		{
			try
			{
				savedPosition = CapturePosition(existing);
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"VehicleSync.RespawnExisting: CapturePosition failed: {ex.Message}");
			}
		}
		if (depot != null)
		{
			try
			{
				depot.RemoveVehicle(existing);
			}
			catch (Exception ex)
			{
				MpLog.WorldFault("VehicleSync.RespawnExisting: depot.RemoveVehicle", ex);
			}
		}
		RemoveVehicle(dto);
		if (!SpawnFresh(dto))
		{
			// старый инстанс уже удалён: повтор + видимость; fleet-мисс
			// (3 × 8 с) добьёт целевой ресинк этой машины автоматически
			ComplainOnce(dto.Id, "respawn failed — deferred, fleet-miss will resync");
			MpOpContext.DeferApply($"respawn failed for {dto.Id}");
			return;
		}
		if (schedule?.Tasks != null && schedule.Tasks.Length != 0)
		{
			RouteSync.ApplyRoute(schedule);
		}
		if (depot != null && savedPosition == null)
		{
			try
			{
				var respawned = FindVehicle(dto.Id);
				if (respawned != null && !respawned.IsAttached)
				{
					depot.AddVehicle(respawned, false, false);
				}
			}
			catch (Exception ex)
			{
				MpLog.WorldFault("VehicleSync.RespawnExisting: depot.AddVehicle", ex);
			}
		}
		if (savedPosition == null)
		{
			return;
		}
		var toAttach = FindVehicle(dto.Id);
		if (toAttach == null)
		{
			return;
		}
		var connection = ResolveConnection(savedPosition.Front?.Connection);
		if (connection == null)
		{
			// трек не резолвился: не молчим — машина уже создана, остаётся в депо
			// (PrepareForDepot выше); помечаем на ресинк, как соседний ApplyAttach
			ComplainOnce(dto.Id, "respawn track unresolved — kept in depot, fleet-miss resync");
			return;
		}
		toAttach.Flipped = savedPosition.Flipped;
		toAttach.gameObject.SetActive(true);
		try
		{
			// путь машины по сообщению хоста (перед → зад) — до постановки: тело ляжет по нему
		ModEntry.VehiclePositions?.SeedFromSpan(toAttach, connection, savedPosition.Front.Position,
			ResolveConnection(savedPosition.Rear?.Connection), savedPosition.Rear?.Position ?? 0f);
		toAttach.Attach(new TrackPosition(connection, savedPosition.Front.Position));
		}
		catch (Exception swallowed)
		{
			MpLog.WorldFault("VehicleSync.RespawnExisting", swallowed);
		}
	}

	private bool SpawnFresh(VehicleDto dto)
	{
		Vehicle vehicle = null;
		try
		{
			vehicle = dto.IsTrain ? Train.Spawn(dto.Id) : Car.Spawn(dto.Id);
			try
			{
				// свежая машина без водителя/имени — выдаём водителя, как делает игра
				var driver = vehicle.Driver;
				if ((object)driver == null || driver.Name == null)
				{
					var person = LazyManager<NamesProvider>.Current.GetPerson();
					typeof(Vehicle).GetProperty("Driver",
						BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(vehicle, person, null);
				}
			}
			catch (Exception ex)
			{
				MpLog.Error($"SpawnFresh driver assign failed: {ex.Message}");
			}
			vehicle.Company = CompanyResolver.Resolve(dto.CompanyId);
			ApplyLabels(vehicle, dto);
			if (dto.BuyTime > 0f)
			{
				try
				{
					typeof(Vehicle).GetProperty("BuyTime", BindingFlags.Instance | BindingFlags.Public
						| BindingFlags.NonPublic)?.GetSetMethod(nonPublic: true)?.Invoke(vehicle, new object[] { dto.BuyTime });
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"VehicleSync.SpawnFresh failed: {ex.Message}");
				}
			}
			if (!ApplyConsist(vehicle, dto.Consist) || vehicle.Units.Count == 0)
			{
				ComplainOnce(dto.Id, "SpawnFresh: consist assembly FAILED (recipe/build/invalidate), discarding vehicle");
				vehicle.Remove();
				vehicle = null;
				return false;
			}
			vehicle.PrepareForDepot();
			try
			{
				if (vehicle.Company == null)
				{
					var company = CompanyResolver.Resolve(dto.CompanyId);
					if (company != null)
					{
						vehicle.Company = company;
					}
					else if (Company.Current != null && !CompanyRegistry.IsSeparate)
					{
						vehicle.Company = Company.Current;
					}
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"VehicleSync.SpawnFresh failed near CompanyResolver.Resolve: {ex.Message}");
			}
			EnsureIdAbove(dto.Id);
			MpLog.Info(
				$"VEHTRACE spawned id={dto.Id} units={vehicle.Units.Count} "
					+ $"depot={(vehicle.Depot != null ? "yes" : "no")} | {VisualState(vehicle)}");
			RouteSync.OnVehicleSpawned(dto.Id);
			TaskStateSync.OnVehicleSpawned(dto.Id);
			ProductionSync.OnVehicleSpawned(dto.Id);
			ProductionSync.ApplyPendingForVehicle(dto.Id);
			vehicle = null;
			return true;
		}
		catch (Exception spawnEx)
		{
			ComplainOnce(dto.Id, $"SpawnFresh failed: {spawnEx.Message}");
			return false;
		}
		finally
		{
			if (vehicle != null)
			{
				try
				{
					vehicle.Remove();
				}
				catch (Exception cleanupEx)
				{
					MpLog.Error($"SpawnFresh: cleanup of half-built vehicle failed: {cleanupEx.Message}");
				}
			}
		}
	}

	private void RemoveVehicle(VehicleDto dto)
	{
		if (dto != null)
		{
			RemoveVehicleById(dto.Id);
		}
	}

	private void RemoveVehicleById(int id)
	{
		try
		{
			var vehicle = FindVehicle(id);
			_complained.Remove(id);
			_fleetMisses.Remove(id);
			_resyncRequestedAt.Remove(id);
			_pendingDepotMembership.Remove(id);
			RouteSync.OnVehicleRemoved(id);
			TaskStateSync.OnVehicleRemoved(id);
			if (vehicle != null)
			{
				if (vehicle.IsAttached)
				{
					vehicle.Detach();
				}
				vehicle.Remove();
			}
		}
		catch (Exception ex)
		{
			ComplainOnce(id, $"RemoveVehicle failed: {ex.Message}");
		}
	}

	// Реплей журнальной продажи: игровой SellVehicle с депо машины (патч продажи
	// на хосте пропускает игру — ScopedCompany владельца, рефанд и уборку делает
	// игра). Нет депо/машины — клиентское удаление по id.
	private void SellVehicleForReplay(int vehicleId)
	{
		try
		{
			var vehicle = FindVehicle(vehicleId);
			var depot = vehicle?.Depot;
			if (vehicle != null && depot != null)
			{
				depot.SellVehicle(vehicle);
				return;
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"VehicleSync.SellVehicleForReplay failed: {ex.Message}");
		}
		RemoveVehicleById(vehicleId);
	}

	// Клиент: периодическая сверка парка с хостом — флаги машин, лишние локальные, недостающие.
	public void HandleFleet(NetMessage msg)
	{
		try
		{
			int[] hostVehicleIds = msg?.VehicleIds;
			var hostIdSet = new HashSet<int>(hostVehicleIds ?? Array.Empty<int>());
			PrunePendingDepotMembership(hostIdSet);
			RetryPendingDepotMembership();
			if (hostVehicleIds != null
				&& msg.VehicleEnabledFlags != null
				&& msg.VehicleTaskIndexes != null
				&& msg.VehicleEnabledFlags.Length == hostVehicleIds.Length
				&& msg.VehicleTaskIndexes.Length == hostVehicleIds.Length)
			{
				ApplyFleetFlags(msg, hostVehicleIds);
			}
			var vehicles = AllVehicles();
			RemoveVehiclesAbsentAtHost(vehicles, hostIdSet);
			// Трассировка всего парка — только при verbose: без гейта каждые 8 с
			// строилась строка на весь флот и дописывалась в файл лога без возможности выключить
			if (MpLog.Verbose)
			{
				var localIdList = new StringBuilder();
				for (int i = 0; i < vehicles.Count; i++)
				{
					if (i > 0)
					{
						localIdList.Append(",");
					}
					localIdList.Append(vehicles[i].Id);
				}
				MpLog.Info(
					$"VEHTRACE fleet check: host=[{string.Join(",", hostVehicleIds ?? Array.Empty<int>())}] local=[{localIdList.ToString()}]");
			}
			RequestMissingVehicles(hostVehicleIds);
		}
		catch (Exception ex)
		{
			MpLog.Error($"HandleFleet failed: {ex.Message}");
		}
	}

	// Состояние каждой машины по параллельным массивам сообщения: включена, номер задачи,
	// авария, ожидание сигнала, обратный порядок обхода.
	private static void ApplyFleetFlags(NetMessage msg, int[] hostVehicleIds)
	{
		for (int i = 0; i < hostVehicleIds.Length; i++)
		{
			var vehicle = FindVehicle(hostVehicleIds[i]);
			if (vehicle == null)
			{
				continue;
			}
			try
			{
				if (vehicle.IsEnabled != msg.VehicleEnabledFlags[i])
				{
					vehicle.IsEnabled = msg.VehicleEnabledFlags[i];
				}
				if (vehicle.Schedule != null && vehicle.Schedule.TaskIndex != msg.VehicleTaskIndexes[i])
				{
					vehicle.Schedule.CopyTaskIndexFrom(msg.VehicleTaskIndexes[i]);
				}
				if (msg.VehicleWreckedFlags != null
					&& i < msg.VehicleWreckedFlags.Length
					&& vehicle.IsWrecked != msg.VehicleWreckedFlags[i])
				{
					ApplyHostWreckState(vehicle, msg.VehicleWreckedFlags[i]);
					MpLog.Info($"VEHTRACE fleet apply: vehicle {vehicle.Id} wrecked={msg.VehicleWreckedFlags[i]}");
				}
				if (msg.VehicleWaitingFlags != null
					&& i < msg.VehicleWaitingFlags.Length
					&& vehicle.IsWaitingForOpenSignal != msg.VehicleWaitingFlags[i])
				{
					SetProtected(vehicle, "IsWaitingForOpenSignal", msg.VehicleWaitingFlags[i]);
				}
				if (msg.VehicleInversedFlags != null
					&& i < msg.VehicleInversedFlags.Length
					&& vehicle.Schedule != null
					&& vehicle.Schedule.TraverseOrderInversed != msg.VehicleInversedFlags[i])
				{
					SetProtected(vehicle.Schedule, "TraverseOrderInversed", msg.VehicleInversedFlags[i]);
				}
				SetClientCurrentTask(vehicle);
			}
			catch (Exception ex)
			{
				// клиент: флаги одного элемента флита; следующий периодический флит переприменит
				MpLog.WorldFault("VehicleSync.ApplyFleetFlags", ex);
			}
		}
	}

	// Флаг хоста — единственный источник крушения. Локальный Wreck на клиенте подавлен
	// (Vehicle_Wreck_Patch), поэтому визуал юнитов надо применить сами: OnWrecked добавляет
	// красные маркеры «разбит» и физику; обратный переход снимает локально возникшие маркеры.
	private static void ApplyHostWreckState(Vehicle vehicle, bool wrecked)
	{
		if (vehicle == null || vehicle.IsWrecked == wrecked)
		{
			return;
		}
		if (wrecked)
		{
			// обломки остаются там, где машину застала авария, и потом уже не поправляются
			ModEntry.VehiclePositions?.PlaceAtHost(vehicle);
		}
		SetProtected(vehicle, "IsWrecked", wrecked);
		var units = vehicle.Units;
		if (units == null)
		{
			return;
		}
		for (int i = 0; i < units.Count; i++)
		{
			var unit = units[i];
			if (unit == null)
			{
				continue;
			}
			if (wrecked)
			{
				unit.OnWrecked();
			}
			else
			{
				RestoreLocallyWreckedUnit(unit);
			}
		}
		if (wrecked)
		{
			// Обновление 25.12: Train/Car.Wreck после base.Wreck() создаёт wreck-суставы
			// и режет коллайдеры юнитов. Клиент Wreck не вызывает, поэтому доделываем это
			// здесь тем же приватным методом игры (false = не restoring-ветка).
			ApplyClientWreckExtras(vehicle);
			ShowWreck(vehicle);
			// уведомление игра шлёт из Vehicle.Wreck, а он на клиенте подавлен: о крушении
			// машины гостя узнавал только хост. Чужие отсеет NotificationManager_Push_Owner_Patch
			Manager<NotificationManager>.Current.PushCritical(S.NotificationVehicleWreckedTitle,
				string.Format(S.NotificationVehicleWreckedMessage, vehicle.Name), new GoToVehicleNotificationAction(vehicle), null);
		}
		MpLog.Info($"VEHTRACE host wreck state applied: vehicle={vehicle.Id} wrecked={wrecked} units={units.Count}");
	}

	// Грохот и дым столкновения: сама игра у гостя их не показывает (VehicleUnit_OnTriggerEnter_Patch)
	private static void ShowWreck(Vehicle vehicle)
	{
		Vector3 at = vehicle.Units[0].Transform.position;
		LazyManager<ParticleManager>.Current.EmitCollision(at);
		Manager<SoundManager>.Current.PlayOnce(new Sound { Clip = R.Audio.Raw.TrainBoom, SimultaneousLimit = 1 }, at);
	}

	private static void ApplyClientWreckExtras(Vehicle vehicle)
	{
		try
		{
			var couplings = vehicle.GetType().GetMethod("CreateWreckCouplings",
				BindingFlags.Instance | BindingFlags.NonPublic);
			couplings?.Invoke(vehicle, new object[] { false });
			Vehicle_OnUpdate_Patch.RefreshWarningIndicator(vehicle);
		}
		catch (Exception ex)
		{
			MpLog.Error($"VehicleSync.ApplyClientWreckExtras: {ex.Message}");
		}
	}

	private static void RestoreLocallyWreckedUnit(VehicleUnit unit)
	{
		var onDetached = typeof(VehicleUnit).GetMethod("OnDetached", BindingFlags.Instance | BindingFlags.NonPublic);
		onDetached?.Invoke(unit, null);
		unit.Exploded = false;
		var onAttachedOrRestored = typeof(VehicleUnit).GetMethod("OnAttachedOrRestored", BindingFlags.Instance | BindingFlags.NonPublic);
		onAttachedOrRestored?.Invoke(unit, null);
	}

	// Машина, которой нет у хоста три сверки подряд, удаляется локально. Черновика из открытого окна у хоста
	// и не должно быть.
	private void RemoveVehiclesAbsentAtHost(List<Vehicle> vehicles, HashSet<int> hostIdSet)
	{
		// внеочередные списки не в счёт: три подряд за секунду удалили бы только что купленную машину
		if (Time.unscaledTime - _lastMissCheck < FleetIntervalSeconds / 2f)
		{
			return;
		}
		_lastMissCheck = Time.unscaledTime;
		for (int i = 0; i < vehicles.Count; i++)
		{
			var localVehicle = vehicles[i];
			if (VehicleDrafts.IsGuestDraft(localVehicle.Id) || hostIdSet.Contains(localVehicle.Id))
			{
				_fleetMisses.Remove(localVehicle.Id);
				continue;
			}
			_fleetMisses.TryGetValue(localVehicle.Id, out var missCount);
			missCount++;
			if (missCount >= FleetMissLimit)
			{
				MpLog.Info($"Fleet check: vehicle {localVehicle.Id} absent at host for {missCount} checks in a row, removing locally");
				RemoveVehicleById(localVehicle.Id);
			}
			else
			{
				_fleetMisses[localVehicle.Id] = missCount;
			}
		}
	}

	// Машины хоста, которых нет локально: запрос их состояния, по каждой не чаще раза в 10 с.
	private void RequestMissingVehicles(int[] hostVehicleIds)
	{
		List<int> missingIds = null;
		float now = Time.unscaledTime;
		if (hostVehicleIds != null)
		{
			foreach (int vehicleId in hostVehicleIds)
			{
				if (FindVehicle(vehicleId) != null)
				{
					_resyncRequestedAt.Remove(vehicleId);
				}
				else if (!_resyncRequestedAt.TryGetValue(vehicleId, out float requestedAt) || now - requestedAt >= ResyncRequestCooldownSeconds)
				{
					_resyncRequestedAt[vehicleId] = now;
					missingIds ??= new List<int>();
					missingIds.Add(vehicleId);
				}
			}
		}
		if (missingIds != null)
		{
			MpLog.Info($"Fleet check: missing {missingIds.Count} vehicle(s) locally, requesting resync: {string.Join(",", missingIds)}");
			ModEntry.Net?.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.VehicleResyncRequest,
				VehicleIds = missingIds.ToArray()
			}));
		}
	}

	private void ApplyDepotMembership(NetMessage msg)
	{
		try
		{
			var vehicle = FindVehicle(msg.VehicleId);
			object depotObject;
			if (msg.DepotRef == null || vehicle == null)
			{
				depotObject = null;
			}
			else
			{
				var building = BuildCapture.FindByRef(msg.DepotRef);
				depotObject = (building is VehicleDepot) ? building : null;
			}
			var depot = (VehicleDepot)depotObject;
			if (vehicle == null || depot == null)
			{
				// применить пока некуда: машина ещё не спавнена (lifecycle в deferred-ретрае)
				// ИЛИ здание депо ещё не захвачено клиентом (F1). Хост пару lifecycle+membership
				// не повторяет, SpawnFresh депо сам не назначает — без буфера membership
				// терялся бы навсегда (M-84); применит дренаж после спавна или ретрай флита
				if (msg.DepotMembershipAdded)
				{
					_pendingDepotMembership[msg.VehicleId] = msg;
				}
				else
				{
					_pendingDepotMembership.Remove(msg.VehicleId);
				}
				MpLog.Info(
					$"VEHTRACE RX depotmembership id={msg.VehicleId} added={msg.DepotMembershipAdded} -> "
						+ $"vehicle={(vehicle != null ? "ok" : "MISSING")} depot={(depot != null ? "ok" : "MISSING")}"
						+ (msg.DepotMembershipAdded ? " (buffered, fleet retries)" : ""));
				return;
			}
			// сообщение применилось: буферный остаток для этого id протух (был старее)
			_pendingDepotMembership.Remove(msg.VehicleId);
			string depotText = msg.DepotRef != null
				? $"{msg.DepotRef.AssetId}@{msg.DepotRef.X},{msg.DepotRef.Y},{msg.DepotRef.Z}"
				: "?";
			MpLog.Info($"VEHTRACE RX depotmembership id={msg.VehicleId} added={msg.DepotMembershipAdded} depot={depotText}");
			if (msg.DepotMembershipAdded)
			{
				if (!vehicle.IsAttached && !depot.GetAllVehicles().Contains(vehicle))
				{
					vehicle.gameObject.SetActive(false);
					depot.AddVehicle(vehicle, false, false);
				}
				// позиционный буфер умирает сразу: его хвост ещё ~10с рендерился бы
				// и оживлял вагон за пределами депо (ApplyRender делает SetActive+Attach)
				ModEntry.VehiclePositions?.ForgetVehicle(msg.VehicleId);
			}
			else
			{
				if (depot.GetAllVehicles().Contains(vehicle))
				{
					depot.RemoveVehicle(vehicle);
				}
				ClearDepot(vehicle);
			}
		}
		catch (Exception ex)
		{
			ComplainOnce(msg.VehicleId, $"ApplyDepotMembership failed: {ex.Message}");
		}
	}

	/// <summary>Отложенное membership депо применяется сразу после успешного спавна
	/// машины, а остатки буфера — каждой сверкой флита (буфер заполняет
	/// ApplyDepotMembership, пока машина не спавнена или депо не резолвится — M-84/F1).</summary>
	private void ApplyPendingDepotMembership(int vehicleId)
	{
		if (_pendingDepotMembership.TryGetValue(vehicleId, out var pending))
		{
			_pendingDepotMembership.Remove(vehicleId);
			ApplyDepotMembership(pending);
		}
	}

	// флит — авторитетный список машин хоста: отложенные membership для id,
	// которых у хоста больше нет, — мусор (словарь не должен только расти)
	private void PrunePendingDepotMembership(HashSet<int> hostIdSet)
	{
		if (_pendingDepotMembership.Count == 0)
		{
			return;
		}
		List<int> stale = null;
		foreach (var pair in _pendingDepotMembership)
		{
			if (!hostIdSet.Contains(pair.Key))
			{
				stale ??= new List<int>();
				stale.Add(pair.Key);
			}
		}
		if (stale != null)
		{
			for (int i = 0; i < stale.Count; i++)
			{
				_pendingDepotMembership.Remove(stale[i]);
			}
		}
	}

	// Ретрай буфера отложенных membership: депо могло не резолвиться на момент
	// прихода сообщения (здание ещё не захвачено клиентом, F1) — каждая сверка
	// флита пробует применить заново. Не резолвившееся возвращается в буфер
	// ApplyDepotMembership'ом и ждёт следующей сверки (или вычистки Prune выше,
	// если хост машину удалит).
	private void RetryPendingDepotMembership()
	{
		if (_pendingDepotMembership.Count == 0)
		{
			return;
		}
		// снимок ключей: применение по ходу переписывает словарь
		var pendingIds = new List<int>(_pendingDepotMembership.Keys);
		for (int i = 0; i < pendingIds.Count; i++)
		{
			ApplyPendingDepotMembership(pendingIds[i]);
		}
	}

	internal static void ClearDepot(Vehicle vehicle)
	{
		try
		{
			var depotProp = typeof(Vehicle).GetProperty("Depot");
			if (depotProp != null && depotProp.CanWrite)
			{
				depotProp.SetValue(vehicle, null, null);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"VehicleSync.ClearDepot failed: {ex.Message}");
		}
	}

	private void ApplyAttach(VehiclePositionDto position)
	{
		if (position == null)
		{
			return;
		}
		try
		{
			var vehicle = FindVehicle(position.VehicleId);
			if (vehicle == null)
			{
				ComplainOnce(position.VehicleId, "ApplyAttach: vehicle not found");
				return;
			}
			var connection = ResolveConnection(position.Front?.Connection);
			MpLog.Info($"VEHTRACE RX attach {Describe(position)} -> exact={(connection != null ? "ok" : "fail")}");
			if (connection == null)
			{
				try
				{
					var depot = vehicle.Depot;
					var spawnConnection = depot.OrNull()?.SpawnConnection;
					if (TrackSync.IsSaneConnection(spawnConnection))
					{
						MpLog.Info($"VEHTRACE RX attach {position.VehicleId} -> fallback depot SpawnConnection");
						connection = spawnConnection;
					}
				}
				catch (Exception ex)
				{
					// клиент: поиск запасного соединения для привязки; привязка продолжит по депо
					MpLog.Swallowed("VehicleSync.ApplyAttach: fallback depot connection", ex);
				}
			}
			if (connection == null)
			{
				MpLog.Error(
					$"ApplyAttach: no live connection for vehicle {position.VehicleId} (ref={DescribeRef(position.Front?.Connection)}, "
						+ $"depot={(vehicle.Depot != null ? "set" : "null")}) — машина остаётся в депо");
				return;
			}
			DetachFromDepotLocally(vehicle);
			if (vehicle.IsAttached)
			{
				vehicle.Detach();
			}
			vehicle.Flipped = position.Flipped;
			vehicle.gameObject.SetActive(true);
			// путь машины по сообщению хоста (перед → зад) — до постановки: тело ляжет по нему
		ModEntry.VehiclePositions?.SeedFromSpan(vehicle, connection, Mathf.Clamp01(position.Front?.Position ?? 0f),
			ResolveConnection(position.Rear?.Connection), Mathf.Clamp01(position.Rear?.Position ?? 0f));
		vehicle.Attach(new TrackPosition(connection, Mathf.Clamp01(position.Front?.Position ?? 0f)));
			try
			{
				MpLog.Info(
					$"VEHTRACE attach done: vehicle {position.VehicleId} bound={vehicle.FrontBound.ToWorldPoint()} "
						+ $"| {VisualState(vehicle)}");
			}
			catch (Exception ex)
			{
				// клиент: трассировочная строка привязки; на состояние машины не влияет
				MpLog.Swallowed("VehicleSync.ApplyAttach: trace", ex);
			}
		}
		catch (Exception ex)
		{
			ComplainOnce(position.VehicleId, $"ApplyAttach failed: {ex.Message}");
		}
	}

	private static string DescribeRef(TrackRefDto connectionRef)
	{
		if (connectionRef == null)
		{
			return "null";
		}
		return $"{connectionRef.AssetId}@{connectionRef.X},{connectionRef.Y},{connectionRef.Z} r{connectionRef.Rotation} "
			+ $"c{connectionRef.ConnectionIndex}";
	}

	private static void DetachFromDepotLocally(Vehicle vehicle)
	{
		try
		{
			var depot = vehicle.Depot;
			if (depot != null)
			{
				if (depot.GetAllVehicles().Contains(vehicle))
				{
					depot.RemoveVehicle(vehicle);
				}
				ClearDepot(vehicle);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"VehicleSync.DetachFromDepotLocally failed: {ex.Message}");
		}
	}

	private void ApplyDetach(VehicleDto dto)
	{
		if (dto == null)
		{
			return;
		}
		try
		{
			var vehicle = FindVehicle(dto.Id);
			// отцеп = вагон «не в игре»: буфер позиций умирает сразу, иначе хвост
			// ещё ~10с рендерился и заново цеплял вагон к рельсам
			ModEntry.VehiclePositions?.ForgetVehicle(dto.Id);
			if (vehicle != null && vehicle.IsAttached)
			{
				vehicle.Detach();
				vehicle.gameObject.SetActive(false);
			}
		}
		catch (Exception ex)
		{
			ComplainOnce(dto.Id, $"ApplyDetach failed: {ex.Message}");
		}
	}
}
