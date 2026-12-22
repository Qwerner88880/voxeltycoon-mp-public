using HarmonyLib;
using UnityEngine;
using VoxelTycoon.Researches;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Режим раздельных компаний: прогресс исследования показывается по компании.
[HarmonyPatch(typeof(ResearchManager), "GetProgress")]
public static class ResearchManager_GetProgress_Patch
{
	private static bool Prefix(ResearchManager __instance, Research research, ref float __result)
	{
		try
		{
			if (!CompanyResearch.IsSeparateActive)
			{
				// Coop-эра: completed с потерянным CompletedDays — полоса 100%
				if (__instance != null && research != null && __instance.IsCompleted(research))
				{
					__result = 1f;
					return false;
				}
				if (ResearchCompanyHelper.TryCoopClientProgressDays(research, out int coopDays))
				{
					__result = research.Days > 0 ? Mathf.Clamp01(coopDays / (float)research.Days) : 1f;
					return false;
				}
				return true;
			}
			string companyGuid = ResearchCompanyHelper.ResolveResearchCompanyGuid();
			if (companyGuid == null)
			{
				return true;
			}
			// Завершённая тема — полоса 100% даже при отставшем/пустом Progress
			if (CompanyResearch.IsCompleted(companyGuid, research.AssetId))
			{
				__result = 1f;
				return false;
			}
			int progressDays = CompanyResearch.GetProgressDays(companyGuid, research.AssetId);
			__result = Mathf.Clamp01(progressDays / (float)research.Days);
			return false;
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("ResearchManager_GetProgress_Patch.Prefix", swallowed);
			return true;
		}
	}
}
