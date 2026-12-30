using System;
using HarmonyLib;
using VoxelTycoon.Buildings;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Researches;

namespace VoxelTycoonMP.Patches;

// Подписи над штаб-квартирой и лабораторией: игра берёт название и цвет Company.Current, то
// есть того, кто за компьютером, и штаб-квартиры всех игроков выглядели своими. На время
// отрисовки «текущей» становится компания-владелец здания.
[HarmonyPatch(typeof(HeadquartersIndicator), "InvalidateContent")]
public static class HeadquartersIndicator_InvalidateContent_Patch
{
	private static void Prefix(Headquarters ____headquarters, out IDisposable __state)
	{
		__state = ScopedCompany.Push(____headquarters.OrNull()?.Company);
	}

	private static void Finalizer(IDisposable __state)
	{
		__state?.Dispose();
	}
}

[HarmonyPatch(typeof(LabIndicator), "InvalidateContent")]
public static class LabIndicator_InvalidateContent_Patch
{
	private static void Prefix(Lab ____lab, out IDisposable __state)
	{
		__state = ScopedCompany.Push(____lab.OrNull()?.Company);
	}

	private static void Finalizer(IDisposable __state)
	{
		__state?.Dispose();
	}
}

#if !GAME_089
// То же на большой карте (в игре 0.89 такой карты нет).
[HarmonyPatch(typeof(HeadquartersIndicator), "TryGetWorldMapIndicator")]
public static class HeadquartersIndicator_WorldMap_Patch
{
	private static void Prefix(Headquarters ____headquarters, out IDisposable __state)
	{
		__state = ScopedCompany.Push(____headquarters.OrNull()?.Company);
	}

	private static void Finalizer(IDisposable __state)
	{
		__state?.Dispose();
	}
}

[HarmonyPatch(typeof(LabIndicator), "TryGetWorldMapIndicator")]
public static class LabIndicator_WorldMap_Patch
{
	private static void Prefix(Lab ____lab, out IDisposable __state)
	{
		__state = ScopedCompany.Push(____lab.OrNull()?.Company);
	}

	private static void Finalizer(IDisposable __state)
	{
		__state?.Dispose();
	}
}
#endif
