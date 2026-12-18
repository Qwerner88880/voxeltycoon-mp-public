using System;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Клиент: отправка хосту просьбы улучшить штаб-квартиру.
public static class HqUpgradeIntentSender
{
	public static void Send(byte companyId)
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && !net.IsHost)
			{
				if (!Permissions.Check(Permissions.Finance, "mp_act_finance"))
				{
					return;
				}
				if (!SessionController.CanSubmitCommands)
				{
					ModEntry.NotifyIntentBlocked();
					return;
				}
				net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.HqUpgradeIntent,
					HqCompanyId = companyId,
					CompanyId = companyId
				}));
				MpLog.Info($"HQ-UPGRADE: интент отправлен (компания {companyId})");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"HqUpgrade send: {ex.Message}");
		}
	}
}
