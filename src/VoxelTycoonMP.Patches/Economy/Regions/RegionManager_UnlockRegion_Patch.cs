using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Хост рассылает открытие региона и записывает лицензию купившей компании.
[HarmonyPatch(typeof(RegionManager), "UnlockRegion")]
public static class RegionManager_UnlockRegion_Patch
{
	// E-03: цена региона до мутации (после UnlockRegion State/Area уже изменились);
	// HostLocalJournal.Append положит её в заголовок записи для crash-реплея.
	// ApplyIntent/реплей отсекаются Eligible (CurrentOpSeq != 0).
	private static void Prefix(Region region)
	{
		RegionOpening.Enter();
		if (region == null || EconomyIntents.Applying || ModEntry.ReplayingJournal || !HostLocalJournal.Eligible)
		{
			return;
		}
		MpOpContext.NoteJournalOpPrice(region.Price);
	}

	private static void Finalizer()
	{
		RegionOpening.Exit();
	}

	private static void Postfix(Region region)
	{
		// содержимое региона — раньше сообщения о его открытии ниже
		RegionOpening.Flush();
		// Применение интента и краш-реплей идут под EconomyIntents.Applying: лицензию,
		// рассылку и запись журнала там делает ApplyRegionUnlock. Здесь — только
		// host-local открытие (свой клик хоста), в т.ч. без подключённых клиентов.
		if (region == null || EconomyIntents.Applying || ModEntry.ReplayingJournal)
		{
			return;
		}
		if (!HostLocalJournal.Eligible)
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
			// Раньше host-local открытие не писалось в OpJournal: после краха регион,
			// лицензия и списанные деньги откатывались к сейву (E-04). Пишем ПОСЛЕ
			// фактического UnlockRegion (Postfix), тем же интентом, который применяет
			// реплей; CompanyId — для читаемости (в реплее плательщик из заголовка).
			HostLocalJournal.Append(new NetMessage
			{
				Type = MsgType.RegionUnlockIntent,
				RegionId = region.Id,
				CompanyId = (byte)(Company.Current != null ? Company.Current.Id : 0)
			}, "region unlock");
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience())
			{
				return;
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
