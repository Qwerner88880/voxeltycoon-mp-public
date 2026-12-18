using HarmonyLib;
using VoxelTycoon.Researches;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Режим раздельных компаний: «завершено X/N дней» считается по компании. Ванильный
// CompletedDays в separate не растёт никогда (день дивертится CompleteDay-патчем в
// CompanyResearchSync), поэтому шапка окна лаборатории (LabWindowOverviewTabHeader.
// GetStatus читает GetCompletedDays) застывала на нуле/загруженном числе. Соседние
// геттеры (GetProgress/GetRemainingDays) патчатся так же.
[HarmonyPatch(typeof(ResearchManager), "GetCompletedDays")]
public static class ResearchManager_GetCompletedDays_Patch
{
	private static bool Prefix(ResearchManager __instance, Research research, ref int __result)
	{
		try
		{
			if (!CompanyResearch.IsSeparateActive)
			{
				return true;
			}
			string companyGuid = ResearchCompanyHelper.ResolveResearchCompanyGuid();
			if (companyGuid == null)
			{
				return true;
			}
			__result = CompanyResearch.GetProgressDays(companyGuid, research.AssetId);
			return false;
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("ResearchManager_GetCompletedDays_Patch.Prefix", swallowed);
			return true;
		}
	}
}
