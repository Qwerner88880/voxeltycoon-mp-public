using System;
using HarmonyLib;
using VoxelTycoon.Tools;
using VoxelTycoon.Tools.TrackBuilder;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Отдаёт план дороги в предпросмотр для других игроков.
[HarmonyPatch(typeof(TrackBuilderTool<Road, RoadBridge, RoadTunnel, Direction4>), "OnUpdate")]
public static class RoadBuilderTool_OnUpdate_Preview_Patch
{
	private static void Postfix(object __instance)
	{
		try
		{
			ModEntry.BuildPreview?.CaptureTrackPlan(__instance);
		}
		catch (Exception ex)
		{
			MpLog.Error($"Road preview OnUpdate failed: {ex.Message}");
		}
	}
}
