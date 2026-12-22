using HarmonyLib;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Cities;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Кнопка «финансировать рост» в окне города: клиент шлёт просьбу хосту.
[HarmonyPatch(typeof(CityWindowOverviewTabGrowthCard), "Fund")]
public static class CityWindowOverviewTabGrowthCard_Fund_Patch
{
	private static float _lastCheatNoticeAt = -10f;

	private static bool Prefix(CityWindowOverviewTabGrowthCard __instance)
	{
		try
		{
			// E-03: цена host-local финансирования до мутации — в заголовок журнала.
			if (HostLocalJournal.Eligible && !AreCheatsEnabled())
			{
				var hostCity = ReadCity(__instance);
				if (hostCity != null)
				{
					MpOpContext.NoteJournalOpPrice(hostCity.FundPrice);
				}
			}
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || net.IsHost)
			{
				return true;
			}
			// Чит-ветка оригинала (10×Grow бесплатно) интент-пути не имеет: хост не может
			// доверять клиентскому флагу читов, а молча подменять бесплатный рост платным
			// финансированием нельзя (UI в чит-режиме показывает цену 0 и не проверяет
			// AcceptsFunding). Блок с тостом — как у VehicleDepot_SellVehicle_Patch.
			if (AreCheatsEnabled())
			{
				if (Time.unscaledTime - _lastCheatNoticeAt > 3f)
				{
					_lastCheatNoticeAt = Time.unscaledTime;
					ModEntry.ShowNotification(MpStrings.Get("mp_action_host_only"));
				}
				return false;
			}
			var city = ReadCity(__instance);
			if (city == null)
			{
				// цель не распознана: оригинал финансировал бы рост города локально, мимо хоста.
				// «Сессия не готова» лгало бы о причине (Ready мог давно наступить) — поэтому
				// тост «действие не выполнено» + лог, чтобы потерю поля обновлением игры было видно
				MpLog.Error(
					"CityFund: город карточки роста не прочитан (поле <City>k__BackingField "
						+ "переименовано обновлением игры?) — действие заблокировано (клиент)");
				ModEntry.ShowNotification(MpStrings.Get("mp_action_failed_rolled_back"));
				return false;
			}
			CityFundIntentSender.SendCityFund(city, 0);
			return false;
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("CityWindowOverviewTabGrowthCard_Fund_Patch.Prefix", swallowed);
			return false;
		}
	}

	// Хост (активная сессия): ванильный Fund уже выполнился (Prefix вернул true). Записываем
	// действие в OpJournal, иначе подтверждённое финансирование города терялось при
	// краш-реплее (E-04). Чит-ветка (10×Grow бесплатно) интентом не описывается —
	// её не журналируем; гость/реплей/активная операция отсекаются Eligible.
	private static void Postfix(CityWindowOverviewTabGrowthCard __instance)
	{
		try
		{
			if (!HostLocalJournal.Eligible || AreCheatsEnabled())
			{
				return;
			}
			var city = ReadCity(__instance);
			if (city == null)
			{
				MpLog.Error("CityFund: город карточки роста не прочитан в Postfix — host-local финансирование не записано в журнал");
				return;
			}
			HostLocalJournal.Append(new NetMessage
			{
				Type = MsgType.CityFundIntent,
				CityId = CityIdMap.ToHost(city.Id),
				DemandItemId = 0,
				CompanyId = CompanyRegistry.MainRecord?.CompanyId ?? 0
			}, "city fund");
		}
		catch (System.Exception swallowed)
		{
			// сбой журналирования host-local действия = потеря краш-восстановления — громко
			MpLog.Error($"CityFund: host-local журналирование не выполнено: {swallowed.Message}");
		}
	}

	private static City ReadCity(CityWindowOverviewTabGrowthCard card)
	{
		try
		{
			object cityObj = AccessTools.Field(typeof(CityWindowOverviewTabCard), "<City>k__BackingField")?.GetValue(card);
			return cityObj as City;
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("CityWindowOverviewTabGrowthCard_Fund_Patch.ReadCity", swallowed);
			return null;
		}
	}

	// Условие чит-ветки Fund оригинала (CityWindowOverviewTabGrowthCard.AreCheatsEnabled):
	// включённые в настройках читы + удерживаемый Shift
	private static bool AreCheatsEnabled()
	{
		var settings = Manager<Settings>.Current;
		return settings != null && settings.Cheats.Value && InputHelper.Shift;
	}
}
