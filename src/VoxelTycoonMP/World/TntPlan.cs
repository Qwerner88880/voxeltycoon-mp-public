using System;
using System.Collections.Generic;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Tools;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// 0.90.0.1: TNTTool.Detonate сначала сносит дополнительные дороги переездов
// (_additionalCrossingRoads), затем TNT.Explode; цена взрыва списывается в
// ToolHelper.Execute. Для сетевого применения нужен тот же план на хосте и
// клиентах, поэтому строим его тем же приватным сборщиком TNTTool.
internal sealed class TntPlan
{
	internal const int MaxNetworkRadius = 48;

	public double Price;

	public List<Road> AdditionalRoads = new List<Road>();

	internal static int ClampRadius(int radius)
	{
		return Math.Max(1, Math.Min(MaxNetworkRadius, radius));
	}

	// 0.90.0.1 TNTTool.Radius setter зовёт InvalidatePowerText -> _hotkey.SetCaption,
	// а _hotkey создаётся только в Activate(). Для расчётного/сетевого инструмента
	// задаём приватное поле _radius напрямую, иначе радиус != 5 даёт NRE.
	internal static TNTTool CreateTool(int radius)
	{
		var tool = new TNTTool();
		var radiusField = AccessTools.Field(typeof(TNTTool), "_radius");
		if (radiusField == null)
		{
			throw new MissingFieldException("TNTTool._radius");
		}
		radiusField.SetValue(tool, ClampRadius(radius));
		return tool;
	}

	public static TntPlan Compute(Xyz center, int radius)
	{
		var tool = CreateTool(radius);
		var collect = AccessTools.Method(typeof(TNTTool), "CollectRemovalTargetsAndGetPrice",
			new[] { typeof(Xyz) }, null);
		if (collect == null)
		{
			throw new MissingMethodException("TNTTool.CollectRemovalTargetsAndGetPrice");
		}
		double price = (double)collect.Invoke(tool, new object[] { center });
		var roads = AccessTools.Field(typeof(TNTTool), "_additionalCrossingRoads")?.GetValue(tool) as List<Road>;
		return new TntPlan
		{
			Price = price,
			AdditionalRoads = roads != null ? new List<Road>(roads) : new List<Road>()
		};
	}

	internal static NetMessage BuildTntMessage(Xyz center, int radius, double price,
		BuildingRefDto[] roadRefs, bool paidTool)
	{
		return new NetMessage
		{
			Type = MsgType.TNTIntent,
			X = center.X,
			Y = center.Y,
			Z = center.Z,
			BuildPrice = ClampRadius(radius),
			Money = price,
			ResearchId = paidTool ? 1 : 0,
			Obstacles = roadRefs
		};
	}

	public static List<Road> ResolveRoads(BuildingRefDto[] refs)
	{
		var result = new List<Road>();
		if (refs == null)
		{
			return result;
		}
		for (int i = 0; i < refs.Length; i++)
		{
			if (BuildCapture.FindByRef(refs[i]) is Road road && !result.Contains(road))
			{
				result.Add(road);
			}
		}
		return result;
	}

	public static BuildingRefDto[] RefsOf(List<Road> roads)
	{
		if (roads == null || roads.Count == 0)
		{
			return null;
		}
		var result = new BuildingRefDto[roads.Count];
		for (int i = 0; i < roads.Count; i++)
		{
			result[i] = BuildCapture.RefOf(roads[i]);
		}
		return result;
	}
}
