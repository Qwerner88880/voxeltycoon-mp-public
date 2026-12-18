using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Хост рассылает открытие региона и записывает лицензию купившей компании.
[HarmonyPatch(typeof(RegionManager), "UnlockRegion")]
public static class RegionManager_UnlockRegion_Patch
{
	private static void Postfix(Region region)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience() || EconomyIntents.Applying)
		{
			return;
		}
		try
		{
			string companyGuid = null;
			if (CompanyRegions.IsSeparateActive && Company.Current != null)
			{
				companyGuid = CompanyRegistry.ByGameId(Company.Current.Id)?.Guid;
				if (!string.IsNullOrEmpty(companyGuid))
				{
					CompanyRegions.Grant(companyGuid, region.Id);
				}
			}
			net.Broadcast(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.RegionUnlockIntent,
				RegionId = region.Id,
				CompanyGuid = companyGuid
			}));
		}
		catch (Exception ex)
		{
			MpLog.Error($"UnlockRegion broadcast failed: {ex}");
		}
	}
}
