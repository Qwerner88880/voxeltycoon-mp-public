using VoxelTycoon;
using VoxelTycoon.Notifications;
using VoxelTycoon.UI;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Что бывает с компанией на третий месяц долга. Счёт месяцев ведёт игра и хранит в сейве:
// 1 и 2 — её предупреждения, на 3 она объявляла банкрота. Здесь 3 значит «живёт с долгом»:
// счёт больше не растёт, раз в месяц приходит напоминание, а выход в плюс обнуляет его.
public static class DebtRules
{
	internal const int LivesInDebt = 3;

	internal enum Step
	{
		// ждать дальше или отдать решение игре
		None,
		// срок банкротства только что наступил
		Bankruptcy,
		// компания уже живёт с долгом, прошёл ещё месяц
		Reminder,
	}

	// false — проверка игры не нужна
	internal static bool BeforeBankruptcyCheck(Company company, ref int negativeMonths, ref float? negativeMoneyTime)
	{
		if (negativeMonths < LivesInDebt - 1 || !negativeMoneyTime.HasValue)
		{
			return true;
		}
		bool online = ModEntry.Net != null && ModEntry.Net.IsActive;
		bool guestCompany = IsGuestCompany(company);
		if (negativeMonths < LivesInDebt && !online && !guestCompany)
		{
			return true;
		}
		var step = Advance(ref negativeMonths, ref negativeMoneyTime,
			LazyManager<TimeManager>.Current.WorldTime, TimeManager.MonthsToGameSeconds(1));
		if (step == Step.None)
		{
			return false;
		}
		if (step == Step.Reminder || guestCompany)
		{
			Remind(company);
		}
		else if (ModEntry.Net.IsHost)
		{
			HostBankruptcy.Ask();
		}
		return false;
	}

	internal static Step Advance(ref int negativeMonths, ref float? negativeMoneyTime, float now, float month)
	{
		if (!(now - negativeMoneyTime > month * (negativeMonths + 1)))
		{
			return Step.None;
		}
		var step = negativeMonths < LivesInDebt ? Step.Bankruptcy : Step.Reminder;
		negativeMonths = LivesInDebt;
		negativeMoneyTime = now - month * LivesInDebt;
		return step;
	}

	private static bool IsGuestCompany(Company company)
	{
		if (!CompanyRegistry.IsSeparate)
		{
			return false;
		}
		var main = CompanyRegistry.GameCompany(CompanyRegistry.MainRecord);
		return main != null && !ReferenceEquals(main, company);
	}

	private static void Remind(Company company)
	{
		if (!OwnCompany.IsForeign(company))
		{
			Manager<NotificationManager>.Current.PushWarning(MpStrings.Get("mp_debt_title"), MpStrings.Get("mp_debt_body"),
				new ShowBudgetSummaryNotificationAction(), Fa.Solid.HouseFlag);
		}
	}
}
