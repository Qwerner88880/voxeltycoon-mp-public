using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools.Builder;

namespace VoxelTycoonMP.Patches;

// Снос препятствий перед постройкой: запоминает, что будет снесено; на клиенте сам снос не выполняется — его сделает хост.
[HarmonyPatch(typeof(BuilderTool), "RemoveObstacles")]
public static class BuilderTool_RemoveObstacles_Patch
{
	private static readonly FieldInfo ObstaclesField = AccessTools.Field(typeof(BuilderTool), "_obstacles");

	private static bool Prefix(BuilderTool __instance)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive)
		{
			return true;
		}
		BuildCapture.Begin();
		if (ObstaclesField != null && ObstaclesField.GetValue(__instance) is IEnumerable<Building> obstacles)
		{
			foreach (var obstacle in obstacles)
			{
				if (obstacle != null)
				{
					BuildCapture.Obstacles.Add(BuildCapture.RefOf(obstacle));
				}
			}
		}
		return net.IsHost;
	}
}
