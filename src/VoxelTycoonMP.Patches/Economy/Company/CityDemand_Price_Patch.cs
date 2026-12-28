using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Cities;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Цена магазина — с бонусом штаб-квартиры только той компании, что сейчас «текущая»: при
// продаже это получатель денег (Store_TryAcceptTransaction_Patch), в окнах — сам игрок.
[HarmonyPatch(typeof(CityDemand), "Price", MethodType.Getter)]
public static class CityDemand_Price_Patch
{
	private static void Postfix(CityDemand __instance, ref double __result)
	{
		// в общей игре цена не меняется — и лишней работы нет
		if (!CompanyRegistry.IsSeparate)
		{
			return;
		}
		try
		{
			__result = HeadquartersPriceBonus.PriceFor(Company.Current, __instance, __result);
		}
		catch (Exception ex)
		{
			MpLog.Error($"CityDemand_Price_Patch: {ex.Message}");
		}
	}
}
