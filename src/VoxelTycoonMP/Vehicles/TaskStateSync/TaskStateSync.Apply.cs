using System;
using System.Reflection;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;
// Состояние расписания, клиент: выставить машине ту же задачу и стадию, что у хоста.
public static partial class TaskStateSync
{
	// внутренний VehicleTask.Cancel: отмена прежней запущенной задачи при переключении
	// (как VehicleSchedule.SetCurrentTask → TryCancelCurrentTask → Cancel)
	private static readonly MethodInfo TaskCancelMethod = typeof(VehicleTask).GetMethod("Cancel",
		BindingFlags.Instance | BindingFlags.NonPublic);

	public static void ApplyTaskStates(NetMessage msg)
	{
		if (msg?.VehicleTaskStates == null)
		{
			return;
		}
		for (int i = 0; i < msg.VehicleTaskStates.Length; i++)
		{
			var taskState = msg.VehicleTaskStates[i];
			try
			{
				Session.Current.Latest[taskState.VehicleId] = taskState;
				var vehicle = VehicleSync.FindByIdSafe(taskState.VehicleId);
				if (vehicle != null)
				{
					ApplyOne(vehicle, taskState);
				}
			}
			catch (Exception ex)
			{
				// частичная мутация возможна — _latest уже обновлён (его переиграют
				// OnVehicleSpawned и ReapplyAfterScheduleChange); гарантированная повторная
				// доставка — только 15-секундный форс SendStates (ForceIntervalSeconds):
				// дедуп-ключ хост уже записал при отправке, поэтому 1-секундный дифф
				// неизменившееся состояние не переотправит (SendStats шлёт счётчики, а не
				// состояния задач); лог оставляем видимым
				MpLog.Error($"ApplyTaskStates failed for vehicle {taskState.VehicleId}: {ex.Message}");
			}
		}
	}

	private static void ApplyOne(Vehicle vehicle, VehicleTaskStateDto dto)
	{
		var schedule = vehicle.Schedule;
		if (schedule == null || ScheduleCurrentTaskProp == null || !ScheduleCurrentTaskProp.CanWrite)
		{
			return;
		}
		// Кадр состояний идёт low-очередью (SendStates → BroadcastLow), расписание — приоритетной
		// (RouteSyncMsg → Broadcast): порядка между очередями нет, и при правке маршрута кадр
		// с новым TaskIndex может обогнать применение расписания. Индекс вне локального списка
		// задач = кадр снят с ещё не применённого расписания: CopyTaskIndexFrom записал бы
		// невалидный TaskIndex, а SwitchCurrentTask отменил бы запущенную задачу (OnStop —
		// дерегистрация со станции). Кадр уже сохранён в _latest (ApplyTaskStates пишет до
		// поиска машины) — его переприменит ReapplyAfterScheduleChange по применению маршрута
		// (RouteSync/RouteEditSync) либо 15-секундный форс SendStates.
		var tasks = schedule.GetTasks();
		if (dto.TaskIndex < 0 || dto.TaskIndex >= tasks.Count)
		{
			// Пустой кадр хоста (задач нет ни у хоста — StageNone и текущей задачи нет):
			// применять нечего, это не рассинхрон. Маршрут без станций даёт пустое расписание
			// на обеих сторонах — «waiting for route sync» тут был бы ложной тревогой.
			if (tasks.Count == 0 && dto.TaskIndex == 0 && !dto.HasCurrent && !dto.IsOverride
				&& dto.Stage == StageNone)
			{
				return;
			}
			MpLog.Dbg($"TaskStateSync.ApplyOne: vehicle {vehicle.Id} task index {dto.TaskIndex} outside local schedule ({tasks.Count} tasks), waiting for route sync");
			return;
		}
		if (schedule.TaskIndex != dto.TaskIndex)
		{
			schedule.CopyTaskIndexFrom(dto.TaskIndex);
		}
		SetInversed(schedule, dto.Inversed);
		object overrideTask = SyncOverrideTask(vehicle, schedule, dto);
		object currentTask = ScheduleCurrentTaskProp.GetValue(schedule, null);
		object desiredTask = null;
		if (dto.HasCurrent)
		{
			desiredTask = dto.IsOverride ? overrideTask : SafeExpectedTask(schedule);
		}
		if (currentTask != desiredTask)
		{
			SwitchCurrentTask(schedule, currentTask, desiredTask);
			currentTask = desiredTask;
		}
		var stationTask = currentTask as VehicleStationTask;
		if (stationTask != null)
		{
			ApplySubTask(vehicle, stationTask, dto.SubTaskIndex, dto.SubTaskState, dto.SubTaskEndTime);
		}
		byte appliedFlags = (byte)(FlagSeen | (dto.HasCurrent ? FlagHasCurrent : 0) | (dto.IsOverride ? FlagIsOverride : 0));
		Session.Current.AppliedFlags[vehicle.Id] = appliedFlags;
		// пер-машинная трассировка — только verbose: Dbg пишет в файл всегда (MpLog.WriteFile),
		// а применений по числу машин на батч — без гейта файл заливает трейс и фллушит его
		// на каждой строке (AutoFlush); интерполяция тоже не должна вычисляться впустую
		if (MpLog.Verbose)
		{
			MpLog.Dbg(
				$"TASKTRACE apply v{vehicle.Id} stage={StageName(dto.Stage)} task={dto.TaskIndex} sub={dto.SubTaskIndex} "
					+ $"state={dto.SubTaskState} end={dto.SubTaskEndTime:0.#}");
		}
	}

	// Подгонка замещающей задачи расписания под кадр: замещаемая задача снимается
	// через RemoveOverrideTask (OnRemove — как в игре, иначе осиротивает молча),
	// замена дедуплицирована ключом депо. Возвращает эффективный OverrideTask
	private static object SyncOverrideTask(Vehicle vehicle, VehicleSchedule schedule, VehicleTaskStateDto dto)
	{
		object overrideTask = ScheduleOverrideTaskProp?.GetValue(schedule, null);
		string overrideRefKey = dto.IsOverride ? RefKeyOf(dto.OverrideDepot) : null;
		if (dto.IsOverride)
		{
			Session.Current.OverrideKey.TryGetValue(vehicle.Id, out var lastKey);
			if (overrideTask == null || lastKey != overrideRefKey)
			{
				object replacementOverrideTask = CreateOverrideTask(vehicle, dto.OverrideDepot);
				if (replacementOverrideTask != null)
				{
					if (overrideTask != null)
					{
						schedule.RemoveOverrideTask();
					}
					if (ScheduleOverrideTaskProp != null && ScheduleOverrideTaskProp.CanWrite)
					{
						ScheduleOverrideTaskProp.SetValue(schedule, replacementOverrideTask, null);
					}
					overrideTask = replacementOverrideTask;
					Session.Current.OverrideKey[vehicle.Id] = overrideRefKey;
				}
			}
		}
		else
		{
			if (overrideTask != null)
			{
				schedule.RemoveOverrideTask();
			}
			overrideTask = null;
			Session.Current.OverrideKey.Remove(vehicle.Id);
		}
		return overrideTask;
	}

	private static void ApplySubTask(Vehicle vehicle, VehicleStationTask stationTask, int subIndex, int transferState, float endTime)
	{
		try
		{
			var subTasks = stationTask.GetSubTasks();
			var subTask = (subIndex >= 0 && subIndex < subTasks.Count) ? subTasks[subIndex] : null;
			if (CurrentSubTaskProp?.GetValue(stationTask, null) != subTask && CurrentSubTaskProp != null && CurrentSubTaskProp.CanWrite)
			{
				CurrentSubTaskProp.SetValue(stationTask, subTask, null);
			}
			if (subTask == null)
			{
				return;
			}
			var transferTask = subTask as TransferTask;
			if (transferTask != null && TransferStateProp != null && TransferStateProp.CanWrite && transferState >= 0)
			{
				try
				{
					TransferStateProp.SetValue(transferTask, Enum.ToObject(TransferStateProp.PropertyType, transferState), null);
				}
				catch (Exception ex)
				{
					// клиент: состояние подзадачи; TaskStateSync периодический — переприменит
					MpLog.WorldFault("TaskStateSync.ApplySubTask: transfer state", ex);
				}
			}
			if (subTask is WaitTask)
			{
				WriteActionEndTime(WaitActionField, subTask, endTime);
			}
			else if (subTask is RefitTask)
			{
				WriteActionEndTime(RefitActionField, subTask, endTime);
			}
			var unitsTask = subTask as UnitsTask;
			if (unitsTask != null)
			{
				ApplyOperationFineWarning(vehicle, stationTask, unitsTask);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplySubTask failed: {ex.Message}");
		}
	}

	// Снятие расписания при его переприменении (RouteSync.CleanScheduleTolerant, обе
	// стороны): перед снятием задач
	// обнулить зеркальную подзадачу, которая ещё не стартовала. ApplySubTask пишет
	// CurrentSubTask, чтобы окно задачи показывало подзадачу хоста (даже когда локальная
	// машина ещё не дошла до старта задачи), а игровой Schedule.Clean → OnRemove →
	// TryCancelCurrentSubTask → Cancel требует СТАРТОВАННОЙ подзадачи
	// (VehicleTask.ThrowIfNotStarted) — на зеркальной он рвётся «Can't Cancel while task
	// is not started». Обнулённая TryCancelCurrentSubTask пропускает, остальной OnRemove
	// для нестартовавших подзадач пуст (SubTask не переопределяет OnRemove), и Clean
	// проходит одним игровым шагом. Стартованную подзадачу не трогаем: отменить её —
	// ровно то, что Clean и должен сделать. Зеркало возвращается сразу после пересборки
	// расписания — TaskStateSync.ReapplyAfterScheduleChange переприменяет кадр хоста
	public static void ClearUnstartedCurrentSubTask(VehicleStationTask stationTask)
	{
		var currentSubTask = stationTask.CurrentSubTask;
		if (currentSubTask == null || currentSubTask.IsStarted)
		{
			return;
		}
		if (CurrentSubTaskProp == null || !CurrentSubTaskProp.CanWrite)
		{
			return;
		}
		try
		{
			CurrentSubTaskProp.SetValue(stationTask, null, null);
		}
		catch (Exception ex)
		{
			// сбой обнуления — снятие расписания уйдёт в поштучный цикл:
			// CleanScheduleTolerant сам сообщит о нём и закончит чистку
			MpLog.Swallowed("TaskStateSync.ClearUnstartedCurrentSubTask", ex);
		}
	}

	private static void ApplyOperationFineWarning(Vehicle vehicle, VehicleStationTask stationTask, UnitsTask unitsTask)
	{
		try
		{
			var destination = stationTask.Destination;
			object locationStation;
			if (destination == null)
			{
				locationStation = null;
			}
			else
			{
				var location = destination.Location;
				locationStation = location?.VehicleStation;
			}
			var station = (VehicleStation)locationStation;
			if (station != null && UnitsWarningField != null)
			{
				// как UnitsTask.OnStart: последний юнит всего состава Vehicle.Units,
				// а не выбранные в задаче GetTargetUnits() — при подмножестве юнитов
				// в задаче множитель и текст предупреждения совпадут с хостом
				var units = vehicle.Units;
				if (units.Count == 0)
				{
					UnitsWarningField.SetValue(unitsTask, null);
					return;
				}
				float operationFineMultiplier = station.GetOperationFineMultiplier(units[units.Count - 1].Offset);
				object warning = operationFineMultiplier >= 2f
					? string.Format((string)S.StationOperationFineWarning, $"<b>{Mathf.RoundToInt(operationFineMultiplier)}x</b>")
					: null;
				UnitsWarningField.SetValue(unitsTask, warning);
			}
		}
		catch (Exception ex)
		{
			// клиент: текст предупреждения в окне задачи — чистая косметика
			MpLog.Swallowed("TaskStateSync.ApplyOperationFineWarning", ex);
		}
	}

	private static void WriteActionEndTime(FieldInfo actionField, SubTask task, float endTime)
	{
		try
		{
			object action = actionField?.GetValue(task);
			if (action != null && EndTimeField != null)
			{
				EndTimeField.SetValue(action, endTime > 0f ? endTime : null);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"TaskStateSync.WriteActionEndTime failed: {ex.Message}");
		}
	}

	private static object CreateOverrideTask(Vehicle vehicle, BuildingRefDto depotRef)
	{
		try
		{
			if (depotRef != null)
			{
				var building = BuildCapture.FindByRef(depotRef);
				var depot = building as VehicleDepot;
				if (depot != null)
				{
					var overrideTask = new DriveToDepotOverrideTask(vehicle);
					overrideTask.Initialize(depot);
					return overrideTask;
				}
			}
			return null;
		}
		catch (Exception ex)
		{
			MpLog.Error($"CreateOverrideTask failed: {ex.Message}");
			return null;
		}
	}

	private static RootTask SafeExpectedTask(VehicleSchedule schedule)
	{
		try
		{
			return schedule.GetExpectedTask();
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TaskStateSync.SafeExpectedTask: schedule.GetExpectedTask", swallowed);
			return null;
		}
	}

	private static void SetInversed(VehicleSchedule schedule, bool value)
	{
		try
		{
			if (ScheduleInversedProp != null && ScheduleInversedProp.CanWrite && schedule.TraverseOrderInversed != value)
			{
				ScheduleInversedProp.SetValue(schedule, value, null);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"TaskStateSync.SetInversed failed: {ex.Message}");
		}
	}

	// Переключение CurrentTask одним игровым шагом — как VehicleSchedule.SetCurrentTask →
	// TryCancelCurrentTask: прежняя ЗАПУЩЕННАЯ задача отменяется (VehicleTask.Cancel останавливает
	// корутину из VehicleTask.Start и зовёт OnStop — VehicleStationTask.OnStop, например,
	// разрегистрирует машину со станции), и только потом пишется новая задача. Без отмены
	// старая задача продолжала бы работать без ссылки из расписания — две «живые» задачи сразу.
	private static void SwitchCurrentTask(VehicleSchedule schedule, object currentTask, object newTask)
	{
		var startedTask = currentTask as VehicleTask;
		if (startedTask != null && startedTask.IsStarted)
		{
			try
			{
				TaskCancelMethod?.Invoke(startedTask, null);
			}
			catch (Exception ex)
			{
				// корутина уже остановлена до OnStop (VehicleTask.Stop), так что исключение
				// из OnStop не роняет применение; периодический канал переприменит состояние
				MpLog.Swallowed("TaskStateSync.SwitchCurrentTask: cancel", ex);
			}
		}
		ScheduleCurrentTaskProp.SetValue(schedule, newTask, null);
	}

	public static void EnsureCurrentTask(Vehicle vehicle)
	{
		try
		{
			var schedule = vehicle.OrNull()?.Schedule;
			if (schedule == null || ScheduleCurrentTaskProp == null || !ScheduleCurrentTaskProp.CanWrite)
			{
				return;
			}
			Session.Current.AppliedFlags.TryGetValue(vehicle.Id, out var flags);
			object currentTask = ScheduleCurrentTaskProp.GetValue(schedule, null);
			if ((flags & FlagSeen) == 0)
			{
				var expected = SafeExpectedTask(schedule);
				if (expected != null && currentTask != expected)
				{
					SwitchCurrentTask(schedule, currentTask, expected);
				}
			}
			else if ((flags & FlagHasCurrent) == 0)
			{
				if (currentTask != null)
				{
					SwitchCurrentTask(schedule, currentTask, null);
				}
			}
			else if ((flags & FlagIsOverride) != 0)
			{
				object overrideTask = ScheduleOverrideTaskProp?.GetValue(schedule, null);
				if (overrideTask != null && currentTask != overrideTask)
				{
					SwitchCurrentTask(schedule, currentTask, overrideTask);
				}
			}
			else
			{
				var expectedTask = SafeExpectedTask(schedule);
				if (expectedTask != null && currentTask != expectedTask)
				{
					SwitchCurrentTask(schedule, currentTask, expectedTask);
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"TaskStateSync.EnsureCurrentTask failed: {ex.Message}");
		}
	}
}
