using HarmonyLib;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

/// <summary>Per-company автозамена: глобальные пороги игры ужесточаются/переопределяются
/// политикой компании-владельца машины. GetReplacePrice: множитель цены — из политики
/// компании, а не глобальный.</summary>
[HarmonyPatch(typeof(VehicleReplacementManager), "GetReplacePrice")]
public static class VehicleReplacementManager_GetReplacePrice_Patch
{
	private static void Postfix(VehicleReplacementRecipe recipe, Vehicle vehicle, bool withThreshold, ref double __result)
	{
		try
		{
			if (!withThreshold || !CompanyRegistry.IsSeparate || vehicle == null || recipe == null)
			{
				return;
			}
			float companyMultiplier = ReplacementPolicy.MoneyMultiplierOf(vehicle);
			if (!float.IsNaN(companyMultiplier) && companyMultiplier > 0f)
			{
				__result = recipe.GetReplacePrice(vehicle) * (double)companyMultiplier;
			}
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("VehicleReplacementManager_GetReplacePrice_Patch.Postfix", swallowed);
		}
	}
}
