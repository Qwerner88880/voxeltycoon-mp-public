using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// На какой задаче расписания находится каждая машина: сбор на хосте и рассылка изменений.
public static partial class TaskStateSync
{
	private const float DirtyMinIntervalSeconds = 0.2f;

	private const float StateIntervalSeconds = 1f;

	private const float ForceIntervalSeconds = 15f;

	private const float StatsIntervalSeconds = 8f;

	// забывается вместе с сетевой игрой: поле в State отдельно сбрасывать не нужно
	private sealed class State
	{
		internal readonly HashSet<int> DirtyVehicles = new();

		internal readonly Dictionary<int, string> LastStateKey = new();

		internal readonly Dictionary<string, string> LastStatsKey = new();

		internal readonly Dictionary<int, VehicleTaskStateDto> Latest = new();

		internal readonly Dictionary<int, string> OverrideKey = new();

		internal readonly Dictionary<int, byte> AppliedFlags = new();
	}

	private static readonly SessionData<State> Session = new();

	// биты _appliedFlags: что последнее применённое состояние задач сказало о машине
	private const byte FlagHasCurrent = 1;

	private const byte FlagIsOverride = 2;

	private const byte FlagSeen = 4;

	private static float _lastDirtySend;

	private static float _lastStateSend;

	private static float _lastForceSend;

	private static float _lastStatsSend;

	private static readonly PropertyInfo ScheduleCurrentTaskProp = typeof(VehicleSchedule).GetProperty("CurrentTask",
		BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

	private static readonly PropertyInfo ScheduleOverrideTaskProp = typeof(VehicleSchedule).GetProperty("OverrideTask",
		BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

	internal static readonly PropertyInfo ScheduleInversedProp = typeof(VehicleSchedule).GetProperty("TraverseOrderInversed",
		BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

	private static readonly PropertyInfo CurrentSubTaskProp = typeof(VehicleStationTask).GetProperty("CurrentSubTask",
		BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

	private static readonly PropertyInfo TransferStateProp = typeof(TransferTask).GetProperty("State",
		BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

	private static readonly FieldInfo RefitActionField = typeof(RefitTask).GetField("_action",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo WaitActionField = typeof(WaitTask).GetField("_action",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo EndTimeField = typeof(VehicleTaskDelayedAction).GetField("_endTime",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo UnitsWarningField = typeof(UnitsTask).GetField("_warning",
		BindingFlags.Instance | BindingFlags.NonPublic);

	/// <summary>Хост: пир загрузил мир (join-gate, ResyncWorldFor) — сбросить кэш
	/// канала, чтобы следующий цикл рассылки ушёл вошедшему полным снимком, а не
	/// диффом. Достаточно ResetCache: клиентские словари (_latest/_appliedFlags/
	/// _overrideKey) на хосте всегда пусты.</summary>
	public static void OnClientReady()
	{
		ResetCache();
	}

	public static void MarkVehicleDirty(Vehicle vehicle)
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && net.IsHost && net.HasAudience() && vehicle != null)
			{
				Session.Current.DirtyVehicles.Add(vehicle.Id);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"TaskStateSync.MarkVehicleDirty failed: {ex.Message}");
		}
	}

	public static void InvalidateVehicleState(int vehicleId)
	{
		try
		{
			Session.Current.LastStateKey.Remove(vehicleId);
			var net = ModEntry.Net;
			if (net != null && net.IsActive && net.IsHost && net.HasAudience())
			{
				Session.Current.DirtyVehicles.Add(vehicleId);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"TaskStateSync.InvalidateVehicleState failed: {ex.Message}");
		}
	}

	public static void OnVehicleSpawned(int vehicleId)
	{
		try
		{
			if (Session.Current.Latest.TryGetValue(vehicleId, out var taskState))
			{
				var vehicle = VehicleSync.FindByIdSafe(vehicleId);
				if (vehicle != null)
				{
					ApplyOne(vehicle, taskState);
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"TaskStateSync.OnVehicleSpawned failed: {ex.Message}");
		}
	}

	public static void ReapplyAfterScheduleChange(Vehicle vehicle)
	{
		try
		{
			if (vehicle != null && Session.Current.Latest.TryGetValue(vehicle.Id, out var taskState))
			{
				ApplyOne(vehicle, taskState);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"TaskStateSync.ReapplyAfterScheduleChange failed: {ex.Message}");
		}
	}

	public static void OnVehicleRemoved(int vehicleId)
	{
		Session.Current.AppliedFlags.Remove(vehicleId);
		Session.Current.Latest.Remove(vehicleId);
		Session.Current.OverrideKey.Remove(vehicleId);
		Session.Current.LastStateKey.Remove(vehicleId);
	}

	public static void UpdateHostFast(NetSession net)
	{
		if (net != null && net.IsActive && net.IsHost && net.HasAudience())
		{
			float now = Time.unscaledTime;
			if (Session.Current.DirtyVehicles.Count > 0 && now - _lastDirtySend >= DirtyMinIntervalSeconds)
			{
				_lastDirtySend = now;
				SendStates(net, ResolveDirty(), force: true);
			}
		}
	}

	public static void UpdateHostSlow(NetSession net, List<Vehicle> all)
	{
		if (net != null && net.IsActive && net.IsHost && net.HasAudience())
		{
			float now = Time.unscaledTime;
			if (all != null && all.Count > 0 && now - _lastStateSend >= StateIntervalSeconds)
			{
				_lastStateSend = now;
				PruneStateKeys(all);
				SendStates(net, all, force: false);
			}
			if (all != null && all.Count > 0 && now - _lastForceSend >= ForceIntervalSeconds)
			{
				_lastForceSend = now;
				SendStates(net, all, force: true);
			}
			if (now - _lastStatsSend >= StatsIntervalSeconds)
			{
				_lastStatsSend = now;
				SendStats(net);
			}
		}
	}

	private static List<Vehicle> ResolveDirty()
	{
		List<Vehicle> dirtyVehicles = null;
		foreach (int dirtyVehicle in Session.Current.DirtyVehicles)
		{
			var vehicle = VehicleSync.FindByIdSafe(dirtyVehicle);
			if (vehicle != null)
			{
				dirtyVehicles ??= new List<Vehicle>();
				dirtyVehicles.Add(vehicle);
			}
		}
		Session.Current.DirtyVehicles.Clear();
		return dirtyVehicles;
	}

	/// <summary>Хостовая чистка ключей отправки: OnVehicleRemoved вызывается только на
	/// клиенте, поэтому записи проданных/удалённых машин иначе жили бы в _lastStateKey
	/// до конца сессии (та же чистка, что у _lastStatsKey в SendStats). all — полный
	/// список живых машин от UpdateHostSlow, НЕ дельта ResolveDirty.</summary>
	private static void PruneStateKeys(List<Vehicle> all)
	{
		if (Session.Current.LastStateKey.Count == 0)
		{
			return;
		}
		HashSet<int> liveIds = null;
		for (int i = 0; i < all.Count; i++)
		{
			(liveIds ??= new HashSet<int>()).Add(all[i].Id);
		}
		if (liveIds == null)
		{
			return;
		}
		List<int> staleIds = null;
		foreach (var pair in Session.Current.LastStateKey)
		{
			if (!liveIds.Contains(pair.Key))
			{
				(staleIds ??= new List<int>()).Add(pair.Key);
			}
		}
		if (staleIds != null)
		{
			for (int i = 0; i < staleIds.Count; i++)
			{
				Session.Current.LastStateKey.Remove(staleIds[i]);
			}
		}
	}

	private static void SendStates(NetSession net, List<Vehicle> vehicles, bool force)
	{
		if (vehicles == null || vehicles.Count == 0)
		{
			return;
		}
		try
		{
			List<VehicleTaskStateDto> pendingStates = null;
			for (int i = 0; i < vehicles.Count; i++)
			{
				var vehicle = vehicles[i];
				var taskState = CaptureState(vehicle);
				if (taskState != null)
				{
					string stateKey = StateKey(taskState);
					if (force || !Session.Current.LastStateKey.TryGetValue(vehicle.Id, out var lastKey) || !(lastKey == stateKey))
					{
						Session.Current.LastStateKey[vehicle.Id] = stateKey;
						pendingStates ??= new List<VehicleTaskStateDto>();
						pendingStates.Add(taskState);
					}
				}
			}
			if (pendingStates != null)
			{
				net.BroadcastLow(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.VehicleTaskState,
					VehicleTaskStates = pendingStates.ToArray(),
					WorldInstanceId = MultiplayerState.WorldInstanceId,
					CaptureSeq = StaleGuard.NextOutgoing()
				}));
				// батч-трейс — тоже только verbose (см. ApplyOne): Dbg пишется в файл всегда,
				// DescribeBatch с интерполяцией не должны вычисляться на каждый dirty/дифф-тик
				if (MpLog.Verbose)
				{
					MpLog.Dbg($"TASKTRACE TX states {pendingStates.Count}{(force ? " (forced)" : "")}: {DescribeBatch(pendingStates)}");
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"TaskStateSync.SendStates failed: {ex.Message}");
		}
	}

	private static string StateKey(VehicleTaskStateDto dto)
	{
		return $"{dto.TaskIndex}|{dto.Inversed}|{dto.HasCurrent}|{dto.IsOverride}|{RefKeyOf(dto.OverrideDepot)}|"
			+ $"{dto.SubTaskIndex}|{dto.SubTaskState}|{dto.SubTaskEndTime:0.##}|{dto.Stage}";
	}

	private static string RefKeyOf(BuildingRefDto depot)
	{
		if (depot == null)
		{
			return "-";
		}
		return $"{depot.AssetId}@{depot.X},{depot.Y},{depot.Z},{depot.Rotation}";
	}

	// Стадии выполнения расписания (VehicleTaskStateDto.Stage); имена для логов — StageName.
	private const int StageNone = 0;          // текущей задачи нет

	private const int StageGoDepot = 1;       // подменённая задача «в депо» (OverrideTask)

	private const int StageTransit = 2;       // едет к станции

	private const int StageArrived = 3;       // приехал, подзадача ещё не началась

	private const int StageUnloading = 4;

	private const int StageLoading = 5;

	private const int StageTransferIdle = 6;  // подзадача погрузки/разгрузки простаивает

	private const int StageWaiting = 7;

	private const int StageRefitting = 8;

	private const int StageDepotStop = 9;     // задача расписания «депо»

	// Снимок того, на какой задаче и стадии находится машина. null = расписания нет или сбой.
	private static VehicleTaskStateDto CaptureState(Vehicle vehicle)
	{
		try
		{
			var schedule = vehicle.Schedule;
			if (schedule == null)
			{
				return null;
			}
			var taskState = new VehicleTaskStateDto
			{
				VehicleId = vehicle.Id,
				TaskIndex = schedule.TaskIndex,
				Inversed = schedule.TraverseOrderInversed
			};
			var currentTask = schedule.CurrentTask;
			taskState.HasCurrent = currentTask != null;
			if (currentTask == null)
			{
				taskState.Stage = StageNone;
				return taskState;
			}
			if (schedule.OverrideTask != null && currentTask == schedule.OverrideTask)
			{
				taskState.IsOverride = true;
				taskState.Stage = StageGoDepot;
				CaptureOverrideDepot(taskState, currentTask);
				return taskState;
			}
			if (currentTask is VehicleDepotTask)
			{
				taskState.Stage = StageDepotStop;
				return taskState;
			}
			var stationTask = currentTask as VehicleStationTask;
			if (stationTask == null)
			{
				return taskState;
			}
			var currentSubTask = stationTask.CurrentSubTask;
			if (currentSubTask == null)
			{
				bool reachedDestination = false;
				try
				{
					reachedDestination = vehicle.IsDestinationReached(stationTask.Destination);
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"TaskStateSync.CaptureState: vehicle.IsDestinationReached failed: {ex.Message}");
				}
				taskState.Stage = reachedDestination ? StageArrived : StageTransit;
				return taskState;
			}
			CaptureSubTask(taskState, currentSubTask);
			return taskState;
		}
		catch (Exception ex)
		{
			MpLog.Error($"TaskStateSync.CaptureState failed: {ex.Message}");
			return null;
		}
	}

	// В какое депо отправлена машина подменённой задачей.
	private static void CaptureOverrideDepot(VehicleTaskStateDto dto, VehicleTask overrideTask)
	{
		try
		{
			var destinationTask = overrideTask as IDestinationTask;
			if (destinationTask != null)
			{
				var destination = destinationTask.Destination;
				var depotDestination = destination as VehicleDepotDestination;
				if (depotDestination != null)
				{
					var location = depotDestination.Location;
					dto.OverrideDepot = BuildCapture.RefOf(location?.Depot);
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"TaskStateSync.CaptureState failed: {ex.Message}");
		}
	}

	// Подзадача на станции: номер, стадия и, для ожидания/переоборудования, время окончания.
	private static void CaptureSubTask(VehicleTaskStateDto dto, SubTask currentSubTask)
	{
		try
		{
			dto.SubTaskIndex = currentSubTask.GetIndex();
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TaskStateSync.CaptureState: currentSubTask.GetIndex", swallowed);
			dto.SubTaskIndex = -1;
		}
		var transferTask = currentSubTask as TransferTask;
		if (transferTask != null)
		{
			dto.SubTaskState = (int)transferTask.State;
			if (transferTask.State == TransferTaskState.Unloading)
			{
				dto.Stage = StageUnloading;
			}
			else if (transferTask.State == TransferTaskState.Loading)
			{
				dto.Stage = StageLoading;
			}
			else
			{
				dto.Stage = StageTransferIdle;
			}
		}
		else if (currentSubTask is WaitTask)
		{
			dto.Stage = StageWaiting;
			float? waitEndTime = ReadActionEndTime(WaitActionField, currentSubTask);
			if (waitEndTime.HasValue)
			{
				dto.SubTaskEndTime = waitEndTime.Value;
			}
		}
		else if (currentSubTask is RefitTask)
		{
			dto.Stage = StageRefitting;
			float? refitEndTime = ReadActionEndTime(RefitActionField, currentSubTask);
			if (refitEndTime.HasValue)
			{
				dto.SubTaskEndTime = refitEndTime.Value;
			}
		}
	}

	private static float? ReadActionEndTime(FieldInfo actionField, SubTask task)
	{
		try
		{
			object action = actionField?.GetValue(task);
			if (action != null)
			{
				object endTimeValue = EndTimeField?.GetValue(action);
				if (endTimeValue is float)
				{
					return (float)endTimeValue;
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"TaskStateSync.ReadActionEndTime failed: {ex.Message}");
		}
		return null;
	}

	public static void ResetCache()
	{
		Session.Reset();
	}

	private static string StageName(int stage)
	{
		return stage switch
		{
			StageGoDepot => "GoDepot",
			StageTransit => "Transit",
			StageArrived => "Arrived",
			StageUnloading => "Unloading",
			StageLoading => "Loading",
			StageTransferIdle => "TransferIdle",
			StageWaiting => "Waiting",
			StageRefitting => "Refitting",
			StageDepotStop => "DepotStop",
			_ => "None",
		};
	}

	private static string DescribeBatch(List<VehicleTaskStateDto> batch)
	{
		var sb = new StringBuilder();
		for (int i = 0; i < batch.Count && i < 12; i++)
		{
			if (i > 0)
			{
				sb.Append("; ");
			}
			sb.Append("v").Append(batch[i].VehicleId).Append("=")
				.Append(StageName(batch[i].Stage))
				.Append("/t")
				.Append(batch[i].TaskIndex)
				.Append("/s")
				.Append(batch[i].SubTaskIndex);
		}
		return sb.ToString();
	}
}
