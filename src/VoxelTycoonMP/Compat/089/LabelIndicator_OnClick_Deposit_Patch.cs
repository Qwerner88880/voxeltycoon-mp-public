using System;
using HarmonyLib;
using VoxelTycoon.Deposits;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Клик по надписи месторождения открывает окно: какие компании там добывают и покупка мест.
// У штатного DepositIndicator обработчика клика нет — используется базовый LabelIndicator.OnClick.
[HarmonyPatch(typeof(LabelIndicator), "OnClick")]
public static class LabelIndicator_OnClick_Deposit_Patch
{
	private static void Postfix(LabelIndicator __instance)
	{
		try
		{
			if (__instance is not DepositIndicator)
			{
				return;
			}
			var deposit = AccessTools.Field(typeof(DepositIndicator), "_deposit")?.GetValue(__instance) as Deposit;
			if (deposit != null)
			{
				DepositWindow.Open(deposit.Id);
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("LabelIndicator_OnClick_Deposit_Patch", swallowed);
		}
	}
}
