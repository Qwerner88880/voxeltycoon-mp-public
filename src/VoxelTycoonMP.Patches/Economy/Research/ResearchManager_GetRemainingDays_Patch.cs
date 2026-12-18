using HarmonyLib;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Researches;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Режим раздельных компаний: оставшиеся дни исследования считаются по компании.
// Параметр «____labs» — поле игры «_labs»: Harmony снимает ровно три подчёркивания.
// С тремя («___labs») поля «labs» в классе нет — патч не применялся ни разу
[HarmonyPatch(typeof(ResearchManager), "GetRemainingDays")]
public static class ResearchManager_GetRemainingDays_Patch
{
	private static bool Prefix(ResearchManager __instance, Research research, ref int __result,
		UniqueList<Lab> ____labs)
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
			int progressDays = CompanyResearch.GetProgressDays(companyGuid, research.AssetId);
			// Дни в работе вычитаются, как в игре: несколько лабораторий одной компании
			// могли начать последний день одна за другой — каждая списывала цену дня и
			// забирала предметы, а засчитывался только день первой завершившей
			int runningDays = RunningDays(____labs, companyGuid, research);
			__result = Mathf.Max(research.Days - progressDays - runningDays, 0);
			return false;
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("ResearchManager_GetRemainingDays_Patch.Prefix", swallowed);
			return true;
		}
	}

	// Лаборатории компании, которые прямо сейчас исследуют эту тему
	private static int RunningDays(UniqueList<Lab> labs, string companyGuid, Research research)
	{
		int running = 0;
		for (int i = 0; i < labs.Count; i++)
		{
			Lab lab = labs[i];
			if (lab.State != LabState.Researching || lab.Research != research)
			{
				continue;
			}
			var owner = lab.Company;
			if (owner != null && CompanyRegistry.ByGameId(owner.Id)?.Guid == companyGuid)
			{
				running++;
			}
		}
		return running;
	}
}
