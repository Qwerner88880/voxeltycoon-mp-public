using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools;
using VoxelTycoon.Tools.Builder;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Локальная проверка призрака здания против зон месторождений и лимита мест: игрок видит
// отказ сразу, а не получает его от хоста после попытки.
[HarmonyPatch(typeof(BuilderTool), "ValidateGhost")]
public static class BuilderTool_ValidateGhost_Deposit_Patch
{
	// кэш: ValidateGhost вызывается каждый кадр, reflection-поиск только один раз (как в BuilderTool_BuildGhost_Patch)
	private static readonly PropertyInfo GhostProp = AccessTools.Property(typeof(BuilderTool), "Ghost");

	private static bool Prefix(BuilderTool __instance, double price, Vector3 hintPosition, ref bool __result)
	{
		try
		{
			var ghost = DepositClaims.Active
				? GhostProp?.GetValue(__instance) as Building
				: null;
			string reason = ghost != null
				? DepositRules.CheckBuilding(ghost, DepositRules.FootprintOf(ghost), Company.Current)
				: null;
			if (reason != null)
			{
				LazyManager<ToolHintManager>.Current.ShowError(hintPosition, price, MpStrings.Reason(reason));
				__result = false;
				return false;
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("BuilderTool_ValidateGhost_Deposit_Patch", swallowed);
		}
		return true;
	}
}
