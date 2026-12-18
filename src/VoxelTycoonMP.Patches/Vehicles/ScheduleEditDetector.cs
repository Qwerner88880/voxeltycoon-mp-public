using System;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Замечает правку расписания игроком и помечает её для отправки (RouteEditSync).
internal static class ScheduleEditDetector
{
	// Помечаем только задачи, уже стоящие в расписании машины: правка игрока
	// приходит от прикреплённой задачи (редактор берёт задачи из
	// Schedule.GetTasks — RouteHelper.Propagate*), а сборка из сетевых DTO
	// (RouteSync.BuildTask) и клонирование CopyFrom строят дерево задач ВНЕ
	// расписания. Без проверки хостовый прегейт TasksResolvable, собирающий
	// задачи до включения SuppressSendDuringApply, сам ставил бы машину в
	// dirty, и через секунду тишины хост рассылал дубль RouteSyncMsg только
	// что применённого расписания.
	internal static void MarkTask(VehicleTask task)
	{
		var schedule = task?.Vehicle.OrNull()?.Schedule;
		if (schedule == null)
		{
			return;
		}
		var root = task as RootTask ?? (task as SubTask)?.ParentTask;
		if (root == null || !schedule.GetTasks().Contains(root))
		{
			return;
		}
		Mark(schedule);
	}

	internal static void Mark(VehicleSchedule schedule)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive)
		{
			return;
		}
		try
		{
			RouteEditSync.MarkDirty(schedule.Vehicle);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ScheduleEditDetector.Mark: RouteEditSync.MarkDirty failed: {ex.Message}");
		}
	}
}
