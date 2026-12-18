using System;
using HarmonyLib;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Порог денег для автозамены: клиент шлёт значение хосту (Prefix). Хост, поменяв порог
// локально (выпадающий список в окне автозамены), рассылает его клиентам (Postfix):
// ReplacementSettingsSync иначе уходил только как реакция на клиентский интент, и окна
// клиентов считали бы цену замены по старому множителю до перезахода (глобальные пороги
// приезжают клиентам только со свежим сейвом при входе).
[HarmonyPatch(typeof(VehicleReplacementManager), "SetMoneyThreshold")]
public static class VehicleReplacementManager_SetMoneyThreshold_Patch
{
	public static bool Applying;

	private static bool Prefix(VehicleType vehicleType, float value)
	{
		if (Applying)
		{
			return true;
		}
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || net.IsHost)
			{
				return true;
			}
			ReplacementSettingsIntentSender.SendMoney(vehicleType, value);
			return false;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("VehicleReplacementManager_SetMoneyThreshold_Patch.Prefix", swallowed);
			return false;
		}
	}

	private static void Postfix(VehicleType vehicleType, float value)
	{
		// Applying — применение синка на клиенте; контекст операции на хосте — порог
		// меняет HandleReplacementSettingsIntent и рассылает синк сам, здесь только
		// ЛОКАЛЬНЫЕ правки хоста (иначе клиентский интент дал бы дубль сообщения)
		var net = ModEntry.Net;
		if (Applying || net == null || !net.IsActive || !net.IsHost || !net.HasAudience())
		{
			return;
		}
		if (MpOpContext.ActorPeerKey != 0)
		{
			return;
		}
		try
		{
			net.Broadcast(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.ReplacementSettingsSync,
				ReplacementVehicleType = (byte)vehicleType,
				ReplacementMoneyThreshold = value,
				ReplacementWearThreshold = float.MinValue,
				CompanyGuid = null
			}));
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("VehicleReplacementManager_SetMoneyThreshold_Patch.Postfix", swallowed);
		}
	}
}
