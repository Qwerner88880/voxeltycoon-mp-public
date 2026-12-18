using System;
using HarmonyLib;
using VoxelTycoon.Tools;
using VoxelTycoon.Tools.TrackBuilder;
using VoxelTycoon.Tracks.Pipes;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Отдаёт план трубы в предпросмотр для других игроков.
[HarmonyPatch(typeof(TrackBuilderTool<Pipe, PipeBridge, PipeTunnel, Direction4>), "OnUpdate")]
public static class PipeBuilderTool_OnUpdate_Preview_Patch
{
	private static void Postfix(object __instance)
	{
		try
		{
			ModEntry.BuildPreview?.CaptureTrackPlan(__instance);
		}
		catch (Exception ex)
		{
			MpLog.Error($"Pipe preview OnUpdate failed: {ex.Message}");
		}
	}
}
