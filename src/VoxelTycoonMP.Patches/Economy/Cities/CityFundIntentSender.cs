using System;
using VoxelTycoon;
using VoxelTycoon.Cities;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Клиент: отправка хосту просьбы профинансировать рост города и переключить связь складов.
public static class CityFundIntentSender
{
	public static void SendCityFund(City city, int demandItemId)
	{
		try
		{
			var net = ModEntry.Net;
			if (city != null && net != null && net.IsActive && !net.IsHost)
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
					Type = MsgType.CityFundIntent,
					// Номера городов у хоста и гостя расходятся при открытии региона: без
					// перевода хост финансировал город с тем же номером — другой
					CityId = CityIdMap.ToHost(city.Id),
					DemandItemId = demandItemId,
					CompanyId = (byte)(Company.Current != null ? Company.Current.Id : 0)
				}));
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("CityFundIntentSender.SendCityFund", swallowed);
		}
	}

	public static void SendStorageLink(IStorageNetworkNode source, IStorageNetworkNode target, bool enabled)
	{
		try
		{
			var net = ModEntry.Net;
			if (source != null && target != null && net != null && net.IsActive && !net.IsHost)
			{
				if (!Permissions.Check(Permissions.Buildings, "mp_act_build_buildings"))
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
					Type = MsgType.StorageLinkIntent,
					SourceNodeId = source.NodeId,
					TargetNodeId = target.NodeId,
					LinkEnabled = enabled,
					CompanyId = (byte)(Company.Current != null ? Company.Current.Id : 0)
				}));
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("CityFundIntentSender.SendStorageLink", swallowed);
		}
	}
}
