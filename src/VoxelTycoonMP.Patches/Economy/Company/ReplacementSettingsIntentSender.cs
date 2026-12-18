using System;
using VoxelTycoon;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Клиент: отправка хосту настроек автозамены транспорта (порог денег, порог износа).
public static class ReplacementSettingsIntentSender
{
	public static void SendMoney(VehicleType vehicleType, float value)
	{
		Send(vehicleType, value, float.MinValue, wearToggled: false);
	}

	public static void SendWear(float threshold, bool toggled)
	{
		Send(0, float.MinValue, threshold, toggled);
	}

	private static void Send(VehicleType vehicleType, float money, float wear, bool wearToggled)
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && !net.IsHost)
			{
				if (!SessionController.CanSubmitCommands)
				{
					ModEntry.NotifyIntentBlocked();
					return;
				}
				// separate-режим: без CompanyGuid хост применяет пороги глобально всем
				// компаниям и пропускает проверку владения — guid обязателен (паттерн
				// RegionManager_UnlockRegion_Patch)
				string companyGuid = null;
				if (CompanyRegistry.IsSeparate && Company.Current != null)
				{
					companyGuid = CompanyRegistry.ByGameId(Company.Current.Id)?.Guid;
				}
				if (CompanyRegistry.IsSeparate && string.IsNullOrEmpty(companyGuid))
				{
					// guid не резолвится — хост отверг бы интент fail-closed («no_company_context»),
					// поэтому отказываем локально с уведомлением, а не молча шлём заведомо
					// отказное сообщение (образец — локальные отказы HqUpgradeIntentSender)
					MpLog.Info("REPLACEMENT-SETTINGS-DENIED: no company context in separate mode");
					ModEntry.ShowNotification(MpStrings.Get("mp_action_denied_reason", MpStrings.Reason("no_company_context")));
					return;
				}
				net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.ReplacementSettingsIntent,
					ReplacementVehicleType = (byte)vehicleType,
					ReplacementMoneyThreshold = money,
					ReplacementWearThreshold = wear,
					ReplacementWearToggled = wearToggled,
					CompanyGuid = companyGuid
				}));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ReplacementSettings send: {ex.Message}");
		}
	}
}
