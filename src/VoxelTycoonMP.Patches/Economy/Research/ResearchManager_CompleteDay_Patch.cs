using HarmonyLib;
using VoxelTycoon.Researches;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Режим раздельных компаний: день исследования засчитывается компании — владельцу лаборатории.
[HarmonyPatch(typeof(ResearchManager), "CompleteDay")]
public static class ResearchManager_CompleteDay_Patch
{
	private static bool Prefix(ResearchManager __instance, Research research)
	{
		// запоминаем режим до рискованных операций: в catch по флагу решаем, можно ли
		// отдать день ванили (в coop — можно, в separate её учёт невидим патченным геттерам)
		bool separate = false;
		try
		{
			separate = CompanyResearch.IsSeparateActive;
			if (!separate)
			{
				return true;
			}
			var lastCompletingLabOwner = Lab_InvalidateState_Patch.LastCompletingLabOwner;
			// consume-once: InvalidateState ставит статик покадрово и не сбрасывает —
			// без обнуления после использования «прилипший» владелец списывал дни
			// чужой (stale) компании в ванильном чит-цикле CompleteDay, а при уже
			// завершённом у неё исследовании (ранний возврат) цикл вис намертво.
			// Обнуление — в finally ПОСЛЕ вызова: в день завершения CompleteDayForCompany
			// синхронно стреляет ResearchCompleted, и ResearchSync.OnResearchCompletedHost
			// по этому статик определяет компанию-владельца лаборатории — обнуление
			// до вызова оставляло бы хендлеру только fallback-компанию хоста
			if (lastCompletingLabOwner != null)
			{
				string companyGuid = CompanyRegistry.ByGameId(lastCompletingLabOwner.Id)?.Guid;
				if (companyGuid != null)
				{
					CompanyResearchSync.CompleteDayForCompany(__instance, companyGuid, research);
				}
				else
				{
					// деньги дня уже списаны со scoped-владельца (Lab.InvalidateState),
					// а ванильный CompletedDays в separate невидим патченным геттерам и при
					// дорастании до Complete кредитовал бы fallback-компанию хоста
					// (ResearchSync.OnResearchCompletedHost): день теряется открыто,
					// но не уходит в невидимую ваниль
					MpLog.Error($"RESEARCH day lost: lab owner company id={lastCompletingLabOwner.Id} is not in the registry (research {research.AssetId})");
				}
				// separate + день лаборатории: ваниль не исполняется никогда —
				// деньги владельца уже потрачены, а её инкремент никто не видит
				return false;
			}
			// без владельца (чит-цикл «Unlock» в ResearchPickerWindow): ваниль обязательна —
			// её Complete доводит IsCompleted до true, иначе цикл вис на невырастающем остатке
			return true;
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("ResearchManager_CompleteDay_Patch.Prefix", swallowed);
			// separate подтверждён до исключения — ваниль не мутируем по тем же причинам;
			// исключение в самом чтении флага — режим неизвестен, прежний fail-open
			return !separate;
		}
		finally
		{
			Lab_InvalidateState_Patch.LastCompletingLabOwner = null;
		}
	}

	// H-1/R-5: в coop ванильный CompletedDays растёт только на хосте; гость
	// Lab.Update не исполняет. Дублируем счётчик дней в __coop_main__ и шлём
	// CompanyResearchSync, чтобы coop-геттеры клиента показали актуальный X/N.
	private static void Postfix(ResearchManager __instance, Research research)
	{
		if (__instance == null || research == null || CompanyResearch.IsSeparateActive || ModEntry.ReplayingJournal)
		{
			return;
		}
		int current = CompanyResearch.GetProgressDays(CompanyResearch.CoopMainKey, research.AssetId);
		int target;
		if (__instance.IsCompleted(research))
		{
			target = research.Days < 0 ? 0 : research.Days;
		}
		else if (current > 0)
		{
			target = current + 1;
		}
		else
		{
			target = __instance.GetCompletedDays(research);
		}
		if (target > 0)
		{
			CompanyResearch.SetProgressDays(CompanyResearch.CoopMainKey, research.AssetId, target);
			ResearchSync.SendCompanyResearchSync();
		}
	}
}
