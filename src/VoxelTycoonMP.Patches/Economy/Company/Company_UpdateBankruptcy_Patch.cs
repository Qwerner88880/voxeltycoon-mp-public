using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Третий месяц долга: гость в раздельном режиме играет дальше, хост решает сам, закончить
// игру или продолжать с долгом (см. DebtRules). В одиночной игре проигрыш прежний.
[HarmonyPatch(typeof(Company), "UpdateBankruptcy")]
public static class Company_UpdateBankruptcy_Patch
{
	private static bool Prefix(Company __instance, ref int ____negativeMonths, ref float? ____negativeMoneyTime)
	{
		try
		{
			return DebtRules.BeforeBankruptcyCheck(__instance, ref ____negativeMonths, ref ____negativeMoneyTime);
		}
		catch (Exception ex)
		{
			MpLog.Error($"Company_UpdateBankruptcy_Patch: {ex}");
			return true;
		}
	}
}
