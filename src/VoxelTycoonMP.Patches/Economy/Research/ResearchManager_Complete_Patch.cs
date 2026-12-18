using HarmonyLib;
using VoxelTycoon.Researches;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Режим раздельных компаний: уже завершённое компанией исследование не завершается повторно.
[HarmonyPatch(typeof(ResearchManager), "Complete")]
public static class ResearchManager_Complete_Patch
{
	/// <summary>Подавление при миграции (перенос объединённой науки в ваниль).</summary>
	public static bool Applying;

	private static bool Prefix(ResearchManager __instance, Research research)
	{
		try
		{
			if (Applying)
			{
				return true;
			}
			if (!CompanyResearch.IsSeparateActive)
			{
				return true;
			}
			string companyGuid = ResearchCompanyHelper.ResolveResearchCompanyGuid();
			if (companyGuid != null && CompanyResearch.IsCompleted(companyGuid, research.AssetId))
			{
				return false;
			}
			return true;
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("ResearchManager_Complete_Patch.Prefix", swallowed);
			return true;
		}
	}
}
