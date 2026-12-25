using System;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Покупка региона: клиент шлёт просьбу хосту.
[HarmonyPatch(typeof(RegionDetailsWindowContent), "Unlock")]
public static class RegionDetails_Unlock_Patch
{
	// Активный клиент вне применения чужой операции: только здесь окно региона ведёт к интенту
	internal static bool ActiveClient
	{
		get
		{
			var net = ModEntry.Net;
			return net != null && net.IsActive && !net.IsHost && !EconomyIntents.Applying;
		}
	}

	private static bool Prefix(RegionDetailsWindowContent __instance)
	{
		if (!ActiveClient)
		{
			return true;
		}
		try
		{
			object regionObj = __instance.GetType()
				.GetField("_region", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(__instance);
			var region = regionObj as Region;
			if (region == null)
			{
				ModEntry.ShowNotification(MpStrings.Get("mp_action_failed_rolled_back"));
				return false;
			}
			if (region.State == RegionState.Visible)
			{
				// С 25.12 UnlockRegion принимает Visible только соседний с уже открытым
				// (RegionManager.CanUnlock). Несоседняя кнопка — это «Got it»: оригинал
				// должен просто закрыть окно, а не слать хосту бесплатный запрос.
				if (!Manager<RegionManager>.Current.CanUnlock(region))
				{
					return true;
				}
				RequestUnlock(region);
				return false;
			}
			if (LicenseOffered(region))
			{
				RequestUnlock(region);
				return false;
			}
			// Кооп либо лицензия уже выдана — интент не нужен. Сюда регион
			// попадает не Visible (Visible ушёл в интент выше), поэтому оригинал
			// не станет покупать, а лишь закроет окно (кнопка «GotIt»).
			return true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"RegionUnlock patch failed: {ex}");
			ModEntry.ShowNotification(MpStrings.Get("mp_action_failed_rolled_back"));
			return false;
		}
	}

	// Уже открытый регион, лицензии на который у компании гостя нет: по нажатию мод продаёт
	// лицензию. Условие общее для нажатия и для надписи на кнопке
	// (RegionDetails_UnlockButton_Patch): где продажа — там и цена на кнопке
	internal static bool LicenseOffered(Region region)
	{
		if (region.State != RegionState.Unlocked || !CompanyRegions.IsSeparateActive)
		{
			return false;
		}
		// Вызывается только у активного клиента, поэтому своя компания — назначенная хостом
		// (CompanyClient.MyCompanyGuid). Scoped-подмена и контекст операции — хостовые
		// механизмы и здесь недостижимы: каскад из research-контекста был не нужен
		// Без права покупать лицензии продажи нет — значит, и цены на кнопке нет: клик по ней
		// всё равно отклоняется по праву, а окно должна закрывать кнопка игры
		if (!Permissions.RegionLicense)
		{
			return false;
		}
		string companyGuid = CompanyClient.MyCompanyGuid;
		return !string.IsNullOrEmpty(companyGuid) && !CompanyRegions.HasLicense(companyGuid, region.Id);
	}

		// Отправка запроса хосту. Право проверяется ДО отправки: при отказе
		// Permissions.Check сам показывает «mp_perm_denied», а безусловное
		// «запрос отправлен» рядом с отказом вводило игрока в заблуждение
		// (SendIntent при отказе права молча не отправляет ничего)
		private static void RequestUnlock(Region region)
		{
			if (!Permissions.Check(Permissions.RegionLicense, "mp_act_unlock_region"))
			{
				return;
			}
			EconomyIntents.SendRegionUnlock(region);
			ModEntry.ShowNotification(MpStrings.Get("mp_unlock_requested"));
		}
}
