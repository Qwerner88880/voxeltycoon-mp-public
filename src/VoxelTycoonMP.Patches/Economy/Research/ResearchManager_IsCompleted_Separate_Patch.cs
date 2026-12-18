using System;
using HarmonyLib;
using VoxelTycoon.Researches;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Режим раздельных компаний: «исследование завершено» отвечает по компании, о которой сейчас идёт речь.
[HarmonyPatch(typeof(ResearchManager), "IsCompleted")]
public static class ResearchManager_IsCompleted_Separate_Patch
{
	private static void Postfix(ResearchManager __instance, Research research, ref bool __result)
	{
		try
		{
			if (!CompanyResearch.IsSeparateActive || research == null)
			{
				return;
			}
			string companyGuid = ResearchCompanyHelper.ResolveResearchCompanyGuid();
			if (companyGuid != null)
			{
				if (CompanyResearch.IsCompleted(companyGuid, research.AssetId))
				{
					__result = true;
				}
				else
				{
					__result = false;
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ResearchManager_IsCompleted_Separate_Patch.Postfix failed: {ex.Message}");
		}
	}
}
