using HarmonyLib;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Раздельный режим: компания гостя не банкротится, владелец только получает предупреждения.
// На третий месяц долга игра помечала её банкротом: гостю ничего не показывала, но переставала
// считать ей проценты по кредиту и месячный бюджет. У компании хоста всё как в игре.
[HarmonyPatch(typeof(Company), "UpdateBankruptcy")]
public static class Company_UpdateBankruptcy_Patch
{
	private const int LastWarningMonth = 2;

	private static void Prefix(Company __instance, ref int ____negativeMonths, ref float? ____negativeMoneyTime)
	{
		if (____negativeMonths < LastWarningMonth || !CompanyRegistry.IsSeparate)
		{
			return;
		}
		var main = CompanyRegistry.GameCompany(CompanyRegistry.MainRecord);
		if (main != null && !ReferenceEquals(main, __instance))
		{
			RepeatLastWarning(ref ____negativeMonths, ref ____negativeMoneyTime,
				LazyManager<TimeManager>.Current.WorldTime, TimeManager.MonthsToGameSeconds(1));
		}
	}

	// Возвращает счёт на месяц назад: через месяц игра снова покажет последнее предупреждение
	internal static void RepeatLastWarning(ref int negativeMonths, ref float? negativeMoneyTime, float now, float month)
	{
		negativeMonths = LastWarningMonth - 1;
		negativeMoneyTime = now - month * negativeMonths;
	}
}
