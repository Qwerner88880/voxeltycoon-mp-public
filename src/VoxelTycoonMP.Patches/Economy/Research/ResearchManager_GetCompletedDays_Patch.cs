using System;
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
				// Coop-эра: completed => Days (ваниль может держать Completed=true с
				// CompletedDays=0 после старого merge/для дефолтных тем) — «N/N», не «0/N».
				if (__instance != null && research != null && __instance.IsCompleted(research))
				{
					__result = research.Days < 0 ? 0 : research.Days;
					return false;
				}
				if (ResearchCompanyHelper.TryCoopClientProgressDays(research, out int coopDays))
				{
					__result = research.Days > 0 ? Math.Min(research.Days, coopDays) : coopDays;
					return false;
				}
				return true;
			}
			string companyGuid = ResearchCompanyHelper.ResolveResearchCompanyGuid();
			if (companyGuid == null)
			{
				return true;
			}
			// У завершённой темы дней ровно Days даже в старом сейве, где Progress
			// не был засижен (Completed=true, Progress=0): иначе UI показывает «0/N»
			// у уже изученного исследования.
			__result = CompanyResearch.IsCompleted(companyGuid, research.AssetId)
				? (research.Days < 0 ? 0 : research.Days)
				: CompanyResearch.GetProgressDays(companyGuid, research.AssetId);
			return false;
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("ResearchManager_GetCompletedDays_Patch.Prefix", swallowed);
			return true;
		}
	}
}
