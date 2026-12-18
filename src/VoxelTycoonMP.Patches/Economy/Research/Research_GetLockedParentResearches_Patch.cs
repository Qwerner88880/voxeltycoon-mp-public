using System.Collections.Generic;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Researches;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Режим раздельных компаний: какие предшествующие исследования ещё не завершены у компании.
[HarmonyPatch(typeof(Research), "GetLockedParentResearches")]
public static class Research_GetLockedParentResearches_Patch
{
	private static bool Prefix(Research __instance, ref ImmutableList<Research> __result)
	{
		try
		{
			if (!CompanyResearch.IsSeparateActive)
			{
				return true;
			}
			string companyGuid = ResearchCompanyHelper.ResolveResearchCompanyGuid();
			var parentResearches = __instance.GetParentResearches();
			var lockedParentResearches = new List<Research>();
			for (int i = 0; i < parentResearches.Count; i++)
			{
				if (!CompanyResearch.IsCompleted(companyGuid, parentResearches[i].AssetId))
				{
					lockedParentResearches.Add(parentResearches[i]);
				}
			}
			__result = new ImmutableList<Research>(lockedParentResearches);
			return false;
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("Research_GetLockedParentResearches_Patch.Prefix", swallowed);
			return true;
		}
	}
}
