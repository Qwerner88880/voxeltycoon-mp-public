using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Вернуть заём: клиент шлёт просьбу хосту; чужой компании — отказ.
[HarmonyPatch(typeof(Company), "Repay")]
public static class Company_Repay_Patch
{
	private static bool Prefix(Company __instance, int count)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			return true;
		}
		try
		{
			if (__instance == Company.Current)
			{
				// Неготовый клиент: возврат не отправляется молча — сообщаем игроку
				// (как HqUpgradeIntentSender/ReplacementSettingsIntentSender)
				if (!SessionController.CanSubmitCommands)
				{
					ModEntry.NotifyIntentBlocked();
					return false;
				}
				MoneyIntents.SendLoanIntent(borrow: false, count);
				return false;
			}
			ModEntry.ShowNotification(MpStrings.Get("mp_foreign_object_denied"));
			return false;
		}
		catch (Exception ex)
		{
			MpLog.Error($"Company_Repay patch: {ex.Message}");
			ModEntry.ShowNotification(MpStrings.Get("mp_action_failed_rolled_back"));
			return false;
		}
	}

	// Хост (активная сессия): ванильный Repay уже прошёл (Prefix вернул true). Запись в OpJournal
	// нужна для краш-реплея; гостевой интент/реплей сюда не пишутся (Eligible).
	private static void Postfix(Company __instance, int count)
	{
		if (__instance == null || count <= 0 || !HostLocalJournal.Eligible)
		{
			return;
		}
		HostLocalJournal.Append(new NetMessage
		{
			Type = MsgType.LoanIntent,
			BuildPrice = 0.0,
			ResearchId = count,
			CompanyId = __instance.Id
		}, "loan repay");
	}
}
