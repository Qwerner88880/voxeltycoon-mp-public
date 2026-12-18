using System;
using HarmonyLib;
using VoxelTycoon.Tools;
using VoxelTycoon.Tools.TrackBuilder;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Отдаёт план конвейера в предпросмотр для других игроков.
[HarmonyPatch(typeof(TrackBuilderTool<Conveyor, ConveyorBridge, ConveyorTunnel, Direction4>), "OnUpdate")]
public static class ConveyorBuilderTool_OnUpdate_Preview_Patch
{
	private static void Postfix(object __instance)
	{
		try
		{
			ModEntry.BuildPreview?.CaptureTrackPlan(__instance);
		}
		catch (Exception ex)
		{
			MpLog.Error($"Conveyor preview OnUpdate failed: {ex.Message}");
		}
	}
}
