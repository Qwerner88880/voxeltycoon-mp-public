using System;
using HarmonyLib;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoon.Serialization;

namespace VoxelTycoonMP.Patches;

// Запуск и остановка машины: клиент шлёт просьбу хосту, хост рассылает результат.
// В обновлении игры появились две перегрузки: SetIsEnabled(bool) и
// SetIsEnabled(bool, bool playUiHorn); короткая делегирует в длинную.
// Патчим только длинную, иначе Harmony не выбирает цель и оба вызова
// проходят через два экземпляра патча (двойной broadcast).
#if GAME_089
// В 0.89 метод один: SetIsEnabled(Vehicle, bool, HornMode).
[HarmonyPatch(typeof(VehicleExtensions), "SetIsEnabled")]
#else
[HarmonyPatch(typeof(VehicleExtensions), "SetIsEnabled", new[] { typeof(Vehicle), typeof(bool), typeof(bool) })]
#endif
public static class VehicleExtensions_SetIsEnabled_Patch
{
	/// <summary>Сетевое применение (хост применяет интент клиента / клиент applies):
		/// Postfix не бродкастит повторно — отправитель уже сделал это сам
	/// (иначе каждый тоггл клиента уходил всем дважды).</summary>
	public static bool Applying;

	private static bool Prefix(Vehicle vehicle, bool value)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			return true;
		}
		// загрузка сейва → оригинал (сеттер вызывается из Read).
		if (SaveManager.LoadingMetadata != null)
		{
			return true;
		}
		if (!Permissions.Check(Permissions.Vehicles, "mp_act_toggle_vehicles"))
		{
			return false;
		}
		try
		{
			if (vehicle != null && vehicle.IsEnabled != value)
			{
				MpLog.Info($"Action: set vehicle {vehicle.Id} enabled={value}{(vehicle.IsInDepot ? " (release from depot)" : "")} -> host");
				if (!SessionController.CanSubmitCommands)
				{
					ModEntry.NotifyIntentBlocked();
					return false;
				}
				net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.VehicleSetEnabledIntent,
					VehicleId = vehicle.Id,
					VehicleEnabled = value
				}));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SetIsEnabled intent failed: {ex.Message}");
		}
		return false;
	}

	private static void Postfix(Vehicle vehicle, bool value)
	{
		if (Applying)
		{
			return;
		}
		var net = ModEntry.Net;
		if (net != null && net.IsActive && net.IsHost && net.HasAudience() && vehicle != null)
		{
			try
			{
				net.Broadcast(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.VehicleSetEnabledIntent,
					VehicleId = vehicle.Id,
					VehicleEnabled = value
				}));
				ModEntry.HurryFleet();
			}
			catch (Exception ex)
			{
				MpLog.Error($"SetIsEnabled broadcast failed: {ex.Message}");
			}
		}
	}
}
