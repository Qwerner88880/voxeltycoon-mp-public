using HarmonyLib;
using VoxelTycoon.Cities;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Кнопка финансирования спроса в окне магазина: клиент шлёт просьбу хосту.
[HarmonyPatch(typeof(StoreWindowOverviewTabFooter), "DoAction")]
public static class StoreWindowOverviewTabFooter_DoAction_Patch
{
	private static bool Prefix(StoreWindowOverviewTabFooter __instance)
	{
		try
		{
			// E-03: цена host-local финансирования спроса до мутации — в заголовок журнала.
			if (HostLocalJournal.Eligible)
			{
				object hostDemandObj = AccessTools.Field(typeof(StoreWindowOverviewTabFooter), "_demand")?.GetValue(__instance);
				if (hostDemandObj is CityDemand hostDemand && hostDemand.City != null && hostDemand.Item != null)
				{
					MpOpContext.NoteJournalOpPrice(hostDemand.FundPrice);
				}
			}
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || net.IsHost)
			{
				return true;
			}
			object demandObj = AccessTools.Field(typeof(StoreWindowOverviewTabFooter), "_demand")?.GetValue(__instance);
			var demand = demandObj as CityDemand;
			if (demand == null || demand.City == null || demand.Item == null)
			{
				// цель не распознана: оригинал финансировал бы спрос локально, мимо хоста.
				// «Сессия не готова» лгало бы о причине — тост «действие не выполнено» + лог
				// с разбором, что именно не прочитано, чтобы потерю поля было видно
				MpLog.Error(
					$"StoreFund: спрос не распознан — demand={(demand != null ? "ok" : "null")}, "
						+ $"city={(demand?.City != null ? "ok" : "null")}, item={(demand?.Item != null ? "ok" : "null")} "
						+ "(поле _demand переименовано обновлением игры?) — действие заблокировано (клиент)");
				ModEntry.ShowNotification(MpStrings.Get("mp_action_failed_rolled_back"));
				return false;
			}
			CityFundIntentSender.SendCityFund(demand.City, demand.Item.AssetId);
			return false;
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("StoreWindowOverviewTabFooter_DoAction_Patch.Prefix", swallowed);
			return false;
		}
	}

	// Хост (активная сессия): ванильный DoAction уже профинансировал спрос. Пишем то же
	// CityFundIntent в OpJournal для краш-реплея (E-04); гость/реплей/операция
	// отсекаются Eligible.
	private static void Postfix(StoreWindowOverviewTabFooter __instance)
	{
		try
		{
			if (!HostLocalJournal.Eligible)
			{
				return;
			}
			object demandObj = AccessTools.Field(typeof(StoreWindowOverviewTabFooter), "_demand")?.GetValue(__instance);
			var demand = demandObj as CityDemand;
			if (demand == null || demand.City == null || demand.Item == null)
			{
				MpLog.Error(
					$"StoreFund: спрос не распознан в Postfix — demand={(demand != null ? "ok" : "null")}, "
						+ $"city={(demand?.City != null ? "ok" : "null")}, item={(demand?.Item != null ? "ok" : "null")} "
						+ "— host-local финансирование не записано в журнал");
				return;
			}
			HostLocalJournal.Append(new NetMessage
			{
				Type = MsgType.CityFundIntent,
				CityId = CityIdMap.ToHost(demand.City.Id),
				DemandItemId = demand.Item.AssetId,
				CompanyId = CompanyRegistry.MainRecord?.CompanyId ?? 0
			}, "store fund");
		}
		catch (System.Exception swallowed)
		{
			// сбой журналирования host-local действия = потеря краш-восстановления — громко
			MpLog.Error($"StoreFund: host-local журналирование не выполнено: {swallowed.Message}");
		}
	}
}
