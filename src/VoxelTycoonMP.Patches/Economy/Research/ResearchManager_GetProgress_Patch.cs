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
				return true;
			}
			string companyGuid = ResearchCompanyHelper.ResolveResearchCompanyGuid();
			if (companyGuid == null)
			{
				return true;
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
