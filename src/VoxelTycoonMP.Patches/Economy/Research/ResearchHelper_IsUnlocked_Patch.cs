using HarmonyLib;
using VoxelTycoon.Researches;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Режим раздельных компаний: «исследование открыто» считается по компании, а не по общему списку игры.
[HarmonyPatch(typeof(ResearchHelper), "IsUnlocked")]
public static class ResearchHelper_IsUnlocked_Patch
{
	private static bool Prefix(Research research, ref bool __result)
	{
		try
		{
			if (!CompanyResearch.IsSeparateActive)
			{
				return true;
			}
			if (research == null)
			{
				__result = true;
				return false;
			}
			string companyGuid = ResearchCompanyHelper.ResolveResearchCompanyGuid();
			if (companyGuid == null)
			{
				// fail-open к ванили, как в соседних геттерах (GetProgress и др.):
				// иначе null-guid запирал всё дерево, а прогресс оставался ванильным
				return true;
			}
			__result = CompanyResearch.IsCompleted(companyGuid, research.AssetId);
			return false;
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("ResearchHelper_IsUnlocked_Patch.Prefix", swallowed);
			return true;
		}
	}
}
