using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools.Builder;

namespace VoxelTycoonMP.Patches;

// Клик гостя по месту постройки: куски пути, которые здание заменит или перестроит под себя,
// снимет хост вместе с постройкой. Игра снимает их до самой постройки, и у гостя рядом со зданием
// оставалась дыра: сам он ничего не строит, а хосту уходил снос без замены.
[HarmonyPatch(typeof(BuilderTool), "OnBuildingGhost")]
public static class BuilderTool_OnBuildingGhost_Patch
{
	private static readonly PropertyInfo HandlersProperty = AccessTools.Property(typeof(BuilderTool), "Handlers");

	private static bool Prefix(BuilderTool __instance)
	{
		var net = ModEntry.Net;
		return net == null || !net.IsActive || net.IsHost || !BuiltByHostWithTracks(__instance);
	}

	private static bool BuiltByHostWithTracks(BuilderTool tool)
	{
		return tool is ConveyorOperatorBuilderTool or VehicleDepotBuilderTool or VehicleStationBuilderTool;
	}

	// Призрачные куски, которые инструмент приготовил вместе со зданием, — на место стоявших
	internal static void PutBack(BuilderTool tool, Building ghost)
	{
		if (tool == null || ghost == null || !BuiltByHostWithTracks(tool)
			|| HandlersProperty.GetValue(tool) is not List<BuilderToolHandler> handlers)
		{
			return;
		}
		foreach (var handler in handlers)
		{
			handler.RemoveGhost(ghost);
		}
	}
}
