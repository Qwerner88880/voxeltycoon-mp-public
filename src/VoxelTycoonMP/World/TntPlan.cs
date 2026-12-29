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
	public double Price;

	public List<Road> AdditionalRoads = new List<Road>();

	public static TntPlan Compute(Xyz center, int radius)
	{
		var tool = new TNTTool { Radius = Math.Max(1, Math.Min(48, radius)) };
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
