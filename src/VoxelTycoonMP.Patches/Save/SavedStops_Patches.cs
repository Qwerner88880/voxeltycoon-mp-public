using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Остановка читается из сохранения: место, которого там нет, заводит SavedStops, и чтение мира не обрывается.
internal static class SavedStopLookup
{
	internal static IEnumerable<CodeInstruction> Substitute(IEnumerable<CodeInstruction> instructions, MethodBase original)
	{
		var lookup = AccessTools.Method(typeof(VehicleDestinationLocationManager), nameof(VehicleDestinationLocationManager.Get));
		var tolerant = AccessTools.Method(typeof(SavedStops), nameof(SavedStops.Get));
		bool replaced = false;
		foreach (var instruction in instructions)
		{
			if (!instruction.Calls(lookup))
			{
				yield return instruction;
				continue;
			}
			yield return new CodeInstruction(OpCodes.Ldarg_0);
			yield return new CodeInstruction(OpCodes.Call, tolerant);
			replaced = true;
		}
		if (!replaced)
		{
			MpLog.Error($"SavedStopLookup: в {original?.DeclaringType?.Name}.{original?.Name} нет поиска места");
		}
	}
}

[HarmonyPatch(typeof(VehicleStationDestination), nameof(VehicleStationDestination.Read))]
public static class VehicleStationDestination_Read_Patch
{
	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
	{
		return SavedStopLookup.Substitute(instructions, original);
	}
}

[HarmonyPatch(typeof(VehicleDepotDestination), nameof(VehicleDepotDestination.Read))]
public static class VehicleDepotDestination_Read_Patch
{
	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
	{
		return SavedStopLookup.Substitute(instructions, original);
	}
}
