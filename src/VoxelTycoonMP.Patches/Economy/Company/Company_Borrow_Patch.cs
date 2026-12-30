using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Взять заём: клиент шлёт просьбу хосту; чужой компании — отказ.
[HarmonyPatch(typeof(Company), "Borrow")]
public static class Company_Borrow_Patch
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
				// Неготовый клиент: заём не отправляется молча — сообщаем игроку
				// (как HqUpgradeIntentSender/ReplacementSettingsIntentSender)
				if (!SessionController.CanSubmitCommands)
				{
					ModEntry.NotifyIntentBlocked();
					return false;
				}
				MoneyIntents.SendLoanIntent(borrow: true, count);
				return false;
			}
			ModEntry.ShowNotification(MpStrings.Get("mp_foreign_object_denied"));
			return false;
		}
		catch (Exception ex)
		{
			MpLog.Error($"Company_Borrow patch: {ex.Message}");
			ModEntry.ShowNotification(MpStrings.Get("mp_action_failed_rolled_back"));
			return false;
		}
	}

	// Хост (активная сессия): ванильный Borrow уже прошёл (Prefix вернул true). Раньше такое
	// действие не попадало в OpJournal и терялось при краш-реплее. Гостевой
	// LoanIntent и реплей отсекаются HostLocalJournal.Eligible, чтобы не задвоить
	// запись конвейера и не журналировать сам реплей.
	private static void Postfix(Company __instance, int count)
	{
		if (__instance == null || count <= 0 || !HostLocalJournal.Eligible)
		{
			return;
		}
		HostLocalJournal.Append(new NetMessage
		{
			Type = MsgType.LoanIntent,
			// перегруженные поля LoanIntent (см. SendLoanIntent): BuildPrice — флаг заёма,
			// ResearchId — число шагов; CompanyId — для читаемости записи (в реплее компания
			// берётся из доверенного заголовка актора)
			BuildPrice = 1.0,
			ResearchId = count,
			CompanyId = __instance.Id
		}, "loan borrow");
	}
}
