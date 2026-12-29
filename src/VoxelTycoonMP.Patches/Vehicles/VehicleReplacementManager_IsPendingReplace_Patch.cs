using HarmonyLib;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

/// <summary>Per-company автозамена: глобальные пороги игры ужесточаются/переопределяются
/// политикой компании-владельца машины. IsPendingReplace: если у компании свой wear-порог
/// и ни один юнит его не превысил — замена НЕ назначается (даже когда глобальный порог
/// сработал).</summary>
[HarmonyPatch(typeof(VehicleReplacementManager), "IsPendingReplace")]
public static class VehicleReplacementManager_IsPendingReplace_Patch
{
	private static void Postfix(Vehicle vehicle, ref bool __result)
	{
		try
		{
			if (!__result || !CompanyRegistry.IsSeparate)
			{
				return;
			}
			if (!MaintenanceOwnership.RecipeAppliesTo(vehicle))
			{
				__result = false;
				return;
			}
			var target = vehicle;
			if (target == null || !ReplacementPolicy.WearToggledOf(target))
			{
				return;
			}
			if (!ReplacementPolicy.WearReachedByPolicy(target))
			{
				// политика компании строже глобального порога: эта машина ещё не «дозрела»
				__result = false;
			}
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("VehicleReplacementManager_IsPendingReplace_Patch.Postfix", swallowed);
		}
	}
}
