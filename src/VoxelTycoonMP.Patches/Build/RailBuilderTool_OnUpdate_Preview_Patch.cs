using System;
using HarmonyLib;
using VoxelTycoon.Tools;
using VoxelTycoon.Tools.TrackBuilder;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Отдаёт план рельсов в предпросмотр для других игроков.
[HarmonyPatch(typeof(TrackBuilderTool<Rail, RailBridge, RailTunnel, Direction8>), "OnUpdate")]
public static class RailBuilderTool_OnUpdate_Preview_Patch
{
	private static void Postfix(object __instance)
	{
		try
		{
			ModEntry.BuildPreview?.CaptureTrackPlan(__instance);
		}
		catch (Exception ex)
		{
			MpLog.Error($"Rail preview OnUpdate failed: {ex.Message}");
		}
	}
}
