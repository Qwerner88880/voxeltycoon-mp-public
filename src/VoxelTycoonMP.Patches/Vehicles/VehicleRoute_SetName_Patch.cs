using System;
using HarmonyLib;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Переименование маршрута: игра просто присваивает VehicleRoute.Name и НИКАКОГО события не поднимает
// (RouteHelper.RenameRoute), поэтому новое имя не уходило ни хосту, ни клиентам.
//  - хост: имя уходит всем вместе с маршрутом (обычная отложенная рассылка);
//  - клиент: правка расписания машины маршрута (в ней имя) уходит хосту, как при любой правке маршрута.
[HarmonyPatch(typeof(VehicleRoute), "set_Name")]
public static class VehicleRoute_SetName_Patch
{
	private static void Postfix(VehicleRoute __instance, string value)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || __instance == null || RouteSync.SuppressRouteEvents
				|| RouteSync.SuppressSendDuringApply || ModEntry.ReplayingJournal)
			{
				return;
			}
			if (net.IsHost)
			{
				RouteSync.SendRouteDebounced(__instance);
				return;
			}
			var members = __instance.Vehicles;
			if (members == null || members.Count == 0)
			{
				// Конструктор маршрута присваивает имя раньше, чем добавляет машину: это
				// создание, а не переименование — снимок расписания уйдёт по RouteCreated.
				// Хост отклонял такое имя (маршрута он ещё не знает), и откат отказа стирал
				// сам снимок: гость не мог сохранить новый маршрут
				if (!RouteEditSync.IsRegistered(__instance))
				{
					return;
				}
				// rename маршрута без машин: name-only интент (хост применяет имя через
				// RouteEditSync.ApplyRenameOnly) — раньше ввод молча откатывался
				if (!SessionController.CanSubmitCommands)
				{
					ModEntry.NotifyIntentBlocked();
					return;
				}
				if (!Permissions.Check(Permissions.Vehicles, "mp_act_edit_routes"))
				{
					return;
				}
				var nameOnly = RouteSync.CaptureRoute(__instance);
				if (nameOnly != null)
				{
					nameOnly.Tasks ??= Array.Empty<RouteTaskDto>();
					net.SendToHost(MpJson.Serialize(new NetMessage
					{
						Type = MsgType.RouteEditIntent,
						Route = nameOnly
					}));
				}
				return;
			}
			var vehicle = members[0];
			if (vehicle != null && vehicle.Route != null)
			{
				RouteEditSync.MarkDirty(vehicle);
			}
		}
		catch (Exception ex)
		{
			MpLog.Swallowed("VehicleRoute_SetName_Patch", ex);
		}
	}
}
