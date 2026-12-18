using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools;
using VoxelTycoon.Tools.TrackBuilder;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

// Дороги и рельсы нельзя тянуть через зону месторождения; конвейеры и трубы — можно
// (иначе шахту не к чему подключить). Локальная проверка плана перед постройкой.
internal static class TrackToolDepositCheck
{
	// Validate зовётся каждый кадр при готовом плане — клетки копим в переиспользуемый
	// список, чтобы драг не мусорил (оба префикса — главный поток, реентерабельности нет)
	private static readonly List<Xyz> _cells = new();

	/// <summary>true = путь запрещён (подсказка показана, результат Validate = false).</summary>
	internal static bool Blocks(object tool, PropertyInfo toBuildProp, TrackKind kind, Vector3 hintPosition, double price)
	{
		try
		{
			if (!DepositClaims.Active)
			{
				return false;
			}
			var plan = toBuildProp?.GetValue(tool) as IEnumerable;
			_cells.Clear();
			if (plan != null)
			{
				foreach (object item in plan)
				{
					if (item is Building track)
					{
						_cells.AddRange(DepositRules.FootprintOf(track));
					}
				}
			}
			string reason = DepositRules.CheckTrackCells(kind, _cells);
			if (reason != null)
			{
				LazyManager<ToolHintManager>.Current.ShowError(hintPosition, price, MpStrings.Reason(reason));
				return true;
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TrackToolDepositCheck.Blocks", swallowed);
		}
		return false;
	}
}

[HarmonyPatch(typeof(TrackBuilderTool<Rail, RailBridge, RailTunnel, Direction8>), "Validate")]
public static class RailBuilderTool_Validate_Deposit_Patch
{
	private static readonly PropertyInfo ToBuildProp =
		AccessTools.Property(typeof(TrackBuilderTool<Rail, RailBridge, RailTunnel, Direction8>), "TracksToBuild");

	private static bool Prefix(object __instance, double price, Vector3 hintPosition, ref bool __result)
	{
		if (TrackToolDepositCheck.Blocks(__instance, ToBuildProp, TrackKind.Rail, hintPosition, price))
		{
			__result = false;
			return false;
		}
		return true;
	}
}

[HarmonyPatch(typeof(TrackBuilderTool<Road, RoadBridge, RoadTunnel, Direction4>), "Validate")]
public static class RoadBuilderTool_Validate_Deposit_Patch
{
	private static readonly PropertyInfo ToBuildProp =
		AccessTools.Property(typeof(TrackBuilderTool<Road, RoadBridge, RoadTunnel, Direction4>), "TracksToBuild");

	private static bool Prefix(object __instance, double price, Vector3 hintPosition, ref bool __result)
	{
		if (TrackToolDepositCheck.Blocks(__instance, ToBuildProp, TrackKind.Road, hintPosition, price))
		{
			__result = false;
			return false;
		}
		return true;
	}
}
