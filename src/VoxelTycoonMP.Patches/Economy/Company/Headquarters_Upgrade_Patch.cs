using HarmonyLib;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Улучшение штаб-квартиры самим хостом (активная сессия): записываем факт Level++ в
// OpJournal для краш-реплея. Патчим Headquarters.Upgrade, а не старт корутины
// CompanyWindow.UpgradeHeadquarters: StartUpgradeSequence сначала ждёт камеру
// (до 1 с), поэтому запись в момент клика опережала бы фактическое изменение
// (и пережила бы отмену/неудачу). Гостевой HqUpgradeIntent применяет Upgrade
// внутри операции — его пишет CompleteHostOperation, сюда не пишем (Eligible).
[HarmonyPatch(typeof(Headquarters), "Upgrade")]
public static class Headquarters_Upgrade_Patch
{
	private static void Prefix(Headquarters __instance, out int __state)
	{
		__state = __instance != null ? __instance.Level : -1;
	}

	private static void Postfix(Headquarters __instance, int __state)
	{
		if (__instance == null || __state < 0 || __instance.Level == __state || !HostLocalJournal.Eligible)
		{
			return;
		}
		var company = __instance.Company;
		if (company == null)
		{
			return;
		}
		HostLocalJournal.Append(new NetMessage
		{
			Type = MsgType.HqUpgradeIntent,
			HqCompanyId = company.Id,
			CompanyId = company.Id
		}, "hq upgrade");
	}
}
