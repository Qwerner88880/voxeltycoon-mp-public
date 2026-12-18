using HarmonyLib;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Game.UI;
using VoxelTycoon.UI;

namespace VoxelTycoonMP.Patches;

// Окно региона для гостя раздельного режима без лицензии на уже открытый регион. Кнопка
// игры подписана «GotIt» (просто закрыть окно), а мод по ней продаёт лицензию за полную цену
// региона. Надпись, цена и доступность — как у закрытого региона: покупка только с ценой на
// кнопке. Игра перерисовывает кнопку каждый кадр (Update → InvalidateUnlockButton)
// Параметр «____region» — поле игры «_region»: Harmony снимает ровно три подчёркивания.
// С тремя («___region») поля «region» в классе нет — патч не применялся ни разу
[HarmonyPatch(typeof(RegionDetailsWindowContent), "InvalidateUnlockButton")]
public static class RegionDetails_UnlockButton_Patch
{
	private static void Postfix(RegionDetailsWindowContent __instance, Region ____region)
	{
		if (____region == null
			|| !RegionDetails_Unlock_Patch.ActiveClient
			|| !RegionDetails_Unlock_Patch.LicenseOffered(____region))
		{
			return;
		}
		bool hasMoney = Company.Current.Money >= ____region.Price;
		__instance.UnlockButton.interactable = hasMoney;
		__instance.UnlockButtonGraphic.color = hasMoney ? UIColors.PrimaryActionButton.Positive.Background : UIColors.PrimaryActionButton.Disabled.Background;
		__instance.UnlockButtonText.color = hasMoney ? UIColors.PrimaryActionButton.Positive.Foreground : UIColors.PrimaryActionButton.Disabled.Foreground;
		string text = string.Format(S.UnlockFor, "<b>" + UIFormat.Money.Format(____region.Price) + "</b>");
		if (!hasMoney)
		{
			text = text + " - " + S.NotEnoughMoney.ToString().ToLower();
		}
		__instance.UnlockButtonText.text = text;
	}
}
