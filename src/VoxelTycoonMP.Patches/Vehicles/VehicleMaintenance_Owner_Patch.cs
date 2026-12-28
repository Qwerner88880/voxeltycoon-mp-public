using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Пора ли в депо: игра сверяла цену с деньгами Company.Current, то есть хоста. Когда хост был
// на мели, машины гостя не обслуживались, хотя платит за них гость.
[HarmonyPatch(typeof(VehicleMaintenanceManager), "TryGetMaintenanceInfo")]
public static class VehicleMaintenanceManager_TryGetMaintenanceInfo_Patch
{
	private static void Prefix(Vehicle vehicle, out IDisposable __state)
	{
		__state = ScopedCompany.Push(vehicle.OrNull()?.Company);
	}

	private static void Finalizer(IDisposable __state)
	{
		__state?.Dispose();
	}
}

// Отложенные деньги игра складывала по всем компаниям сразу: ремонт машин одного игрока
// занимал деньги другого. Компания берётся из окружающей операции (патч выше).
[HarmonyPatch(typeof(VehicleMaintenanceManager.MaintenanceInfoCollection), "ReservedMoney", MethodType.Getter)]
public static class MaintenanceInfoCollection_ReservedMoney_Patch
{
	private static void Postfix(VehicleMaintenanceManager.MaintenanceInfoCollection __instance, ref double __result)
	{
		if (CompanyRegistry.IsSeparate && __result != 0.0)
		{
			__result = MaintenanceOwnership.ReservedFor(Company.Current, __instance.Items);
		}
	}
}

// Ближайшее депо игра искала среди всех на карте — машина уезжала в депо другой компании.
[HarmonyPatch(typeof(VehicleDepotHelper), "GetNearestDepot")]
public static class VehicleDepotHelper_GetNearestDepot_Patch
{
	private static void Prefix(Vehicle vehicle, ref Func<VehicleDepot, bool> filter)
	{
		if (CompanyRegistry.IsSeparate && vehicle.Company != null)
		{
			filter = MaintenanceOwnership.OwnDepotsOnly(vehicle.Company, filter);
		}
	}
}

// Правило автозамены хоста подхватывало такие же машины гостя и меняло их за его деньги.
// По этому же методу игра считает, сколько машин осталось заменить.
[HarmonyPatch(typeof(VehicleReplacementManager), "TryGetRecipe")]
public static class VehicleReplacementManager_TryGetRecipe_Patch
{
	private static void Postfix(Vehicle vehicle, ref bool __result)
	{
		if (__result && !MaintenanceOwnership.RecipeAppliesTo(vehicle))
		{
			__result = false;
		}
	}
}
