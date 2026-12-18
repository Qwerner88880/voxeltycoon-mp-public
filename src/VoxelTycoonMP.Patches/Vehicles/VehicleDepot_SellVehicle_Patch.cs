using System;
using HarmonyLib;
using UnityEngine;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Продажа машины: на хосте деньги получает компания — владелец машины (ScopedCompany),
// удаление разносят клиентам VehicleDepot_RemoveVehicle_Patch и VehicleSync. У клиента
// продажа блокируется: sell-интента в протоколе нет, а локальное исполнение игры
// (RemoveVehicle + AddMoney + vehicle.Remove) расходило бы миры — деньги перезатёр бы
// MoneySync, но машина исчезла бы только в мире продавца. Блок с тостом — как у
// TimeControls.SetTimeScale.
[HarmonyPatch(typeof(VehicleDepot), "SellVehicle")]
public static class VehicleDepot_SellVehicle_Patch
{
	private static float _lastNoticeAt = -10f;

	private static bool Prefix(Vehicle vehicle, out IDisposable __state)
	{
		var net = ModEntry.Net;
		if (net != null && net.IsActive && !net.IsHost)
		{
			if (Time.unscaledTime - _lastNoticeAt > 3f)
			{
				_lastNoticeAt = Time.unscaledTime;
				ModEntry.ShowNotification(MpStrings.Get("mp_action_host_only"));
			}
			__state = null;
			return false;
		}
		__state = ScopedCompany.Push(vehicle.Company);
		return true;
	}

	private static void Finalizer(IDisposable __state)
	{
		__state?.Dispose();
	}
}
