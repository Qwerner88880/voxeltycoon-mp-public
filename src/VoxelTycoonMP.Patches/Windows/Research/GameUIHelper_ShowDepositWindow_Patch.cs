using System;
using HarmonyLib;
using VoxelTycoon.Deposits;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// С 25.12.2026 игра открывает своё DepositWindow: новый override в DepositIndicator.OnClick,
// а также клики из RegionDetailsWindow и WorldMapView идут через этот единый helper.
// У MP-окна свои claim'ы, остатки и покупка мест, поэтому перехватываем точку входа.
[HarmonyPatch(typeof(GameUIHelper), nameof(GameUIHelper.ShowDepositWindow))]
public static class GameUIHelper_ShowDepositWindow_Patch
{
	private static bool Prefix(Deposit deposit)
	{
		try
		{
			if (deposit == null)
			{
				return true;
			}
			VoxelTycoonMP.Ui.DepositWindow.Open(deposit.Id);
			return false;
		}
		catch (Exception swallowed)
		{
			MpLog.Error($"GameUIHelper_ShowDepositWindow_Patch: {swallowed.Message}");
			return true;
		}
	}
}
