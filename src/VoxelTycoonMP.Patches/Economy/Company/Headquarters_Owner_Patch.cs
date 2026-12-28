using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Штаб-квартира принадлежит компании-владельцу здания, а не той, что сейчас за компьютером
// (см. HeadquartersOwnership).
[HarmonyPatch(typeof(Headquarters), "OnBuiltOrRestored")]
public static class Headquarters_OnBuiltOrRestored_Patch
{
	private static void Postfix()
	{
		try
		{
			HeadquartersOwnership.Refresh();
		}
		catch (Exception ex)
		{
			MpLog.Error($"Headquarters_OnBuiltOrRestored_Patch: {ex}");
		}
	}
}

// Игра при сносе любой штаб-квартиры обнуляла ссылку текущей компании, даже если снесли чужую.
[HarmonyPatch(typeof(Headquarters), "OnRemoved")]
public static class Headquarters_OnRemoved_Patch
{
	private static void Postfix(Headquarters __instance)
	{
		try
		{
			// призрак инструмента постройки тоже проходит через OnRemoved — его не считаем
			if (__instance.IsBuilt || HeadquartersOwnership.IsLinked(__instance))
			{
				HeadquartersOwnership.Refresh();
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"Headquarters_OnRemoved_Patch: {ex}");
		}
	}
}

// «Можно улучшить штаб-квартиру» — только владельцу: Update идёт у каждого здания на каждом
// компьютере, и хост получал уведомления о штаб-квартирах гостей.
[HarmonyPatch(typeof(Headquarters), "Update")]
public static class Headquarters_Update_Patch
{
	private static bool Prefix(Headquarters __instance)
	{
		return __instance.Company == Company.Current;
	}
}
