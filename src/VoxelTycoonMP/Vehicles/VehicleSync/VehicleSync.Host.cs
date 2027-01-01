using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Хост: UpdateHost, флит-рассылка, полный стейт по запросу, захват позиций/состава/жизненного цикла/депо.
public partial class VehicleSync
{
	public static bool SuppressRestore;

	// Список машин уходит раз в восемь секунд и может обогнать только что посланную команду: об аварии гость
	// узнавал поздно, а включённая машина снова стояла до следующего списка. Поэтому после них — сразу свежий
	internal void HurryFleet()
	{
		_fleetHurried = true;
	}

	public void UpdateHost(NetSession net)
	{
		if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience())
		{
			return;
		}
		TaskStateSync.UpdateHostFast(net);
		bool fleetDue = Time.unscaledTime - _lastFleetSend >= (_fleetHurried ? HurriedFleetSeconds : FleetIntervalSeconds);
		// один интервал со стримом (раньше здесь был литерал 0.25 при
		// SendIntervalSeconds=0.1 — фактическая частота расходилась с заявленной);
		// интервал тем меньше, чем выше скорость игры: на ×N машина между пакетами
		// проходит в N раз больше пути
		bool positionsDue = Time.unscaledTime - _lastPositionSend >= VehiclePositionStream.HostSendIntervalSeconds();
		if (!positionsDue && !fleetDue)
		{
			return;
		}
		if (positionsDue)
		{
			_lastPositionSend = Time.unscaledTime;
		}
		if (fleetDue)
		{
			_lastFleetSend = Time.unscaledTime;
			_fleetHurried = false;
		}
		try
		{
			var vehicles = AllVehicles();
			Positions.UpdateHost(net, vehicles);
			if (fleetDue)
			{
				SendFleet(net, vehicles);
			}
			TaskStateSync.UpdateHostSlow(net, vehicles);
		}
		catch (Exception ex)
		{
			MpLog.Error($"VehicleSync.UpdateHost failed: {ex.Message}");
		}
	}

	private static void SendFleet(NetSession net, List<Vehicle> all)
	{
		try
		{
			// сломанное перечисление даёт пустой список: рассылать его как
			// авторитетный флит нельзя — клиенты после трёх сверок удалят все
			// свои машины (M-85)
			if (AllVehiclesBroken)
			{
				return;
			}
			List<int> vehicleIds = null;
			List<bool> enabledFlags = null;
			List<int> taskIndexes = null;
			List<bool> wreckedFlags = null;
			List<bool> waitingFlags = null;
			List<bool> inversedFlags = null;
			for (int i = 0; i < all.Count; i++)
			{
				var vehicle = all[i];
				try
				{
					if (!vehicle.IsBought)
					{
						continue;
					}
				}
				catch (Exception ex)
				{
					// fail-closed: машина с исключением чтения — не рассылаем как валидную
					MpLog.WorldFault("VehicleSync.SendFleet: IsBought", ex);
					continue;
				}
				bool vehicleEnabled = false;
				int taskIndex = 0;
				try
				{
					if (vehicle.Schedule != null)
					{
						taskIndex = vehicle.Schedule.TaskIndex;
						vehicleEnabled = vehicle.Schedule.TraverseOrderInversed;
					}
				}
				catch (Exception ex)
				{
					// fail-closed, как у IsBought выше: дефолты 0/false ушли бы клиенту
					// как авторитетные (CopyTaskIndexFrom(0), TraverseOrderInversed=false)
					// и тихо рассинхронили расписание; машину без читаемого расписания
					// в флит не включаем — клиент догонит следующим флитом или ресинком
					MpLog.WorldFault("VehicleSync.SendFleet: schedule", ex);
					continue;
				}
				vehicleIds ??= new List<int>();
				enabledFlags ??= new List<bool>();
				taskIndexes ??= new List<int>();
				wreckedFlags ??= new List<bool>();
				waitingFlags ??= new List<bool>();
				inversedFlags ??= new List<bool>();
				vehicleIds.Add(vehicle.Id);
				enabledFlags.Add(vehicle.IsEnabled);
				wreckedFlags.Add(vehicle.IsWrecked);
				waitingFlags.Add(vehicle.IsWaitingForOpenSignal);
				taskIndexes.Add(taskIndex);
				inversedFlags.Add(vehicleEnabled);
			}
			net.BroadcastLow(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.VehicleFleet,
				VehicleIds = vehicleIds?.ToArray(),
				VehicleEnabledFlags = enabledFlags?.ToArray(),
				VehicleTaskIndexes = taskIndexes?.ToArray(),
				VehicleWreckedFlags = wreckedFlags?.ToArray(),
				VehicleWaitingFlags = waitingFlags?.ToArray(),
				VehicleInversedFlags = inversedFlags?.ToArray(),
				// VehicleGoHomeFlags больше не отправляется — на клиенте его
				// никто не применял (HandleFleet поля не знает), состояние доезжает
				// каналом VehicleTaskState (OverrideTask-реконструкция); мёртвый трафик убран
			}));
			// периодический трейс (раз в FleetIntervalSeconds) — Dbg, как TASKTRACE TX:
			// Info писал бы полный состав парка в Unity-консоль/Player.log каждые 8 с
			MpLog.Dbg(
				$"VEHTRACE TX fleet ids=[{(vehicleIds != null ? string.Join(",", vehicleIds) : "")}] "
					+ $"enabled=[{(enabledFlags != null ? string.Join(",", enabledFlags) : "")}] "
					+ $"tasks=[{(taskIndexes != null ? string.Join(",", taskIndexes) : "")}]");
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendFleet failed: {ex.Message}");
		}
	}

	public static void SendFullVehicleState(Vehicle vehicle)
	{
		if (vehicle.Units.Count == 0)
		{
			MpLog.Info($"SendFullVehicleState: vehicle {vehicle.Id} has no units — skipping (editor draft?)");
			return;
		}
		TaskStateSync.InvalidateVehicleState(vehicle.Id);
		ModEntry.Production?.ForgetVehicle(vehicle.Id);
		SendLifecycleAdded(vehicle);
		if (vehicle.Depot != null)
		{
			SendDepotMembership(vehicle, vehicle.Depot, added: true);
		}
		if (vehicle.IsAttached)
		{
			SendAttachState(vehicle, attached: true);
		}
		try
		{
			var route = vehicle.Route;
			if (route != null && !route.IsDead && route.Vehicles.Count > 0)
			{
				RouteSync.SendRoute(route, removed: false);
			}
			else
			{
				// мёртвый/пустой маршрут — НЕ выходим: шлём индивидуальное
				// расписание как при route == null (пустой CaptureSchedule просто не
				// отправится); живой маршрут обработан веткой выше
				try
				{
					var schedule = RouteEditSync.CaptureSchedule(vehicle);
					if (schedule != null && schedule.Tasks != null && schedule.Tasks.Length != 0)
					{
						var net = ModEntry.Net;
						// IsHost — как в SendLifecycle/SendDepotMembership/SendAttachState:
						// единственный отправитель состояния машин без actor-гарда,
						// а приём RouteSyncMsg отправителя не проверяет
						if (net != null && net.IsActive && net.IsHost && net.HasAudience())
						{
							MpLog.Info(
								$"SendFullVehicleState: sending individual schedule of vehicle {vehicle.Id} "
									+ $"(tasks={schedule.Tasks.Length})");
							net.Broadcast(MpJson.Serialize(new NetMessage
							{
								Type = MsgType.RouteSyncMsg,
								Route = schedule
							}));
						}
					}
					return;
				}
				catch (Exception ex)
				{
					MpLog.Error($"SendFullVehicleState schedule failed: {ex.Message}");
					return;
				}
			}
		}
		catch (Exception routeError)
		{
			MpLog.Error($"SendFullVehicleState route failed: {routeError.Message}");
		}
	}

	public static void HandleResyncRequest(NetMessage msg)
	{
		if (msg?.VehicleIds == null || msg.VehicleIds.Length == 0)
		{
			// запрос без id больше не игнорируется — полный флит ВСЕМ машин
			// (раньше повторные пустые запросы висели без ответа)
			if (msg != null && ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.IsHost && ModEntry.Net.HasAudience())
			{
				MpLog.Info("VehicleResyncRequest без id — полный флит-снапшот");
				SendFleet(ModEntry.Net, AllVehicles());
			}
			return;
		}
		int[] vehicleIds = msg.VehicleIds;
		for (int i = 0; i < vehicleIds.Length; i++)
		{
			try
			{
				var trackUnit = LazyManager<TrackUnitManager>.Current.FindById(vehicleIds[i]);
				var vehicle = trackUnit as Vehicle;
				if (vehicle != null)
				{
					MpLog.Info($"Fleet resync: sending full state for vehicle {vehicleIds[i]}");
					SendFullVehicleState(vehicle);
				}
			}
			catch (Exception ex)
			{
				MpLog.Error($"HandleResyncRequest one failed: {ex.Message}");
			}
		}
	}

	private static VehiclePositionDto CapturePosition(Vehicle vehicle)
	{
		var front = CaptureBound(vehicle.FrontBound);
		if (front == null)
		{
			return null;
		}
		return new VehiclePositionDto
		{
			VehicleId = vehicle.Id,
			Front = front,
			Rear = CaptureBound(vehicle.RearBound),
			Flipped = vehicle.Flipped,
			Velocity = SafeWorldVelocity(vehicle)
		};
	}

	private static float SafeWorldVelocity(Vehicle vehicle)
	{
		try
		{
			return Mathf.Max(vehicle.WorldVelocity, 0f);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("VehicleSync.SafeWorldVelocity: Mathf.Max", swallowed);
			return 0f;
		}
	}

	private static VehicleBoundDto CaptureBound(TrackPosition bound)
	{
		try
		{
			if (bound.Connection == null || bound.Connection.Track == null)
			{
				return null;
			}
			var trackRef = BuildCapture.RefOf(bound.Connection.Track);
			return new VehicleBoundDto
			{
				Connection = new TrackRefDto
				{
					AssetId = trackRef.AssetId,
					X = trackRef.X,
					Y = trackRef.Y,
					Z = trackRef.Z,
					Rotation = trackRef.Rotation,
					Shape = trackRef.Shape,
					ConnectionIndex = bound.Connection.Index
				},
				Position = bound.Position
			};
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("VehicleSync.CaptureBound", swallowed);
			return null;
		}
	}

	public static void SendLifecycleAdded(Vehicle vehicle)
	{
		SendLifecycle(vehicle, removed: false);
	}

	public static void SendLifecycleRemoved(Vehicle vehicle)
	{
		SendLifecycle(vehicle, removed: true);
	}

	private static void SendLifecycle(Vehicle vehicle, bool removed)
	{
		try
		{
			var net = ModEntry.Net;
			// Удаление машины, совершённое самим хостом (продажа из UI/драйвера — у
			// гостя продажи нет, sell-интента не существует): записываем tombstone
			// в журнал ДО гарда аудитории, чтобы реплей после краша не воскрешал
			// проданное. Реплей удаления деньги не возвращает — цена известна
			// (чекпоинт до продажи, рефанд после краша теряется). Внутри op-окна
			// гостевой операции запись уже сделал общий путь по интенту.
			if (removed && vehicle != null && net != null && net.IsActive && net.IsHost
				&& MpOpContext.CurrentOpSeq == 0 && !ModEntry.ReplayingJournal && !SuppressRestore)
			{
				OperationStreams.BumpWorldSeq();
				var tombstone = new NetMessage
				{
					Type = MsgType.VehicleLifecycle,
					VehicleRemoved = true,
					Vehicle = new VehicleDto { Id = vehicle.Id }
				};
				Patches.TrackBuildSync.InjectWorldSeq(tombstone, OperationStreams.WorldSeq);
				OpJournal.Append(OperationStreams.WorldSeq, MpJson.Serialize(tombstone));
			}
			if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience() || vehicle == null || SuppressRestore)
			{
				return;
			}
			if (!removed && vehicle.Units.Count == 0)
			{
				MpLog.Dbg($"SendLifecycle: vehicle {vehicle.Id} has no units yet (draft), not broadcasting");
				return;
			}
			var message = new NetMessage
			{
				Type = MsgType.VehicleLifecycle,
				VehicleRemoved = removed,
				Vehicle = removed ? new VehicleDto
				{
					Id = vehicle.Id
				} : CaptureVehicle(vehicle)
			};
			if (!removed && message.Vehicle != null && !vehicle.IsBought)
			{
				// игра ставит машину в депо и только потом, в этом же кадре, отмечает купленной
				message.Vehicle.BuyTime = LazyManager<TimeManager>.Current.WorldTime;
			}
			MpOpContext.Tag(message);
			if (message.Vehicle != null)
			{
				MpLog.Info($"VEHTRACE TX lifecycle {(removed ? "REMOVE " : "ADD ")}{Describe(message.Vehicle)}");
				ModEntry.Production?.ForgetVehicle(vehicle.Id);
				net.Broadcast(MpJson.Serialize(message));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendLifecycle failed: {ex.Message}");
		}
	}

	public static VehicleDto CaptureVehicle(Vehicle vehicle)
	{
		try
		{
			var captured = new VehicleDto
			{
				Id = vehicle.Id,
				IsTrain = vehicle is Train,
				Name = VoxelTycoonMP.Patches.VehicleNames.Canonicalize(vehicle.Name),
				CompanyId = (byte)(vehicle.Company != null ? vehicle.Company.Id : 0),
				BuyTime = vehicle.BuyTime,
				ServiceFrequency = (byte)vehicle.ServiceFrequency
			};
			var items = vehicle.Consist.Items;
			if (items.Count > 0)
			{
				captured.Consist = new VehicleConsistItemDto[items.Count];
				for (int i = 0; i < items.Count; i++)
				{
					captured.Consist[i] = CaptureRecipeInstance(items[i]);
				}
			}
			return captured;
		}
		catch (Exception ex)
		{
			MpLog.Error($"CaptureVehicle failed: {ex.Message}");
			return null;
		}
	}

	public static void SendDepotMembership(Vehicle vehicle, VehicleDepot depot, bool added)
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && net.IsHost && net.HasAudience() && !SuppressRestore)
			{
				var message = new NetMessage
				{
					Type = MsgType.VehicleDepotMembership,
					VehicleId = vehicle.Id,
					DepotRef = BuildCapture.RefOf(depot),
					DepotMembershipAdded = added
				};
				net.Broadcast(MpJson.Serialize(message));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendDepotMembership failed: {ex.Message}");
		}
	}

	public static void SendAttachState(Vehicle vehicle, bool attached)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience() || SuppressRestore)
			{
				return;
			}
			var message = new NetMessage
			{
				Type = MsgType.VehicleAttach,
				VehicleAttach = attached,
				Vehicle = new VehicleDto
				{
					Id = vehicle.Id
				}
			};
			if (attached)
			{
				var position = CapturePosition(vehicle);
				if (position == null)
				{
					// снять позицию не удалось (мёртвая передняя связь): attach без
					// позиции не имеет смысла — клиентский ApplyAttach по null-позиции
					// молча выходит. Раньше здесь были молчаливые return без рассылки
					// и журнала; теперь once-per-id журнал (attach — событие, но у одной
					// битой машины может срабатывать повторно). Клиента вылечат
					// membership-removed при выпуске из депо или флит-мисс-ресинк
					ComplainOnce(vehicle.Id, "SendAttachState: position capture failed — attach not broadcast, client keeps vehicle in depot until depot release/resync");
					return;
				}
				message.VehiclePosition = position;
			}
			net.Broadcast(MpJson.Serialize(message));
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendAttachState failed: {ex.Message}");
		}
	}

	private static VehicleConsistItemDto CaptureRecipeInstance(VehicleRecipeInstance instance)
	{
		var consistItem = new VehicleConsistItemDto
		{
			RecipeId = instance.Original.AssetId,
			Livery = instance.LiveryName,
			Flipped = instance.Flipped
		};
		try
		{
			var sections = instance.Original.Sections;
			var instanceSections = instance.Sections;
			if (sections != null && sections.Length != 0)
			{
				int[] sectionCounts = new int[sections.Length];
				for (int i = 0; i < sections.Length; i++)
				{
					int unitCount = 0;
					if (i < instanceSections.Count)
					{
						unitCount = instanceSections[i].Units.Count;
					}
					int unitsPerSection = sections[i].Units != null ? sections[i].Units.Length : 0;
					sectionCounts[i] = unitsPerSection > 0 ? (unitCount / unitsPerSection) : 0;
				}
				consistItem.SectionCounts = sectionCounts;
			}
			var sourceSections = instance.Sections;
			for (int i = 0; i < sourceSections.Count; i++)
			{
				var units = sourceSections[i].Units;
				for (int j = 0; j < units.Count; j++)
				{
					try
					{
						if (units[j].HasStorages() && units[j].Storage != null && units[j].Storage.Item != null)
						{
							consistItem.StorageItemId = units[j].Storage.Item.AssetId;
							break;
						}
					}
					catch (Exception ex)
					{
						MpLog.Dbg($"VehicleSync.CaptureRecipeInstance failed: {ex.Message}");
					}
				}
				if (consistItem.StorageItemId != 0)
				{
					break;
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"CaptureRecipeInstance failed: {ex.Message}");
		}
		return consistItem;
	}
}
