using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Game.UI.VehicleReplacement;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Число машин в окне компании и списки в окне автозамены игра брала по всем машинам мира.
// В раздельном режиме вместо общего списка подставляются машины своей компании.
internal static class OwnVehiclesOnly
{
	internal static IEnumerable<CodeInstruction> Substitute(IEnumerable<CodeInstruction> instructions, MethodBase original)
	{
		var all = AccessTools.Method(typeof(VehicleManager), nameof(VehicleManager.GetAll), new[] { typeof(VehicleType) });
		var own = AccessTools.Method(typeof(OwnVehiclesOnly), nameof(GetOwn));
		var result = new List<CodeInstruction>(instructions);
		int replaced = 0;
		foreach (var instruction in result)
		{
			if (instruction.Calls(all))
			{
				instruction.opcode = System.Reflection.Emit.OpCodes.Call;
				instruction.operand = own;
				replaced++;
			}
		}
		if (replaced == 0)
		{
			MpLog.Error($"OwnVehiclesOnly: в {original?.DeclaringType?.Name}.{original?.Name} нет запроса списка машин");
		}
		return result;
	}

	public static ImmutableList<Vehicle> GetOwn(VehicleManager manager, VehicleType vehicleType)
	{
		var all = manager.GetAll(vehicleType);
		if (!CompanyRegistry.IsSeparate)
		{
			return all;
		}
		var own = new List<Vehicle>();
		for (int i = 0; i < all.Count; i++)
		{
			if (!OwnCompany.IsForeign(all[i].Company))
			{
				own.Add(all[i]);
			}
		}
		return own.ToImmutableList();
	}
}

[HarmonyPatch(typeof(CompanyHelper), "GetCarCount")]
public static class CompanyHelper_GetCarCount_Patch
{
	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
	{
		return OwnVehiclesOnly.Substitute(instructions, original);
	}
}

[HarmonyPatch(typeof(CompanyHelper), "GetTrainCount")]
public static class CompanyHelper_GetTrainCount_Patch
{
	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
	{
		return OwnVehiclesOnly.Substitute(instructions, original);
	}
}

[HarmonyPatch(typeof(CreateVehicleReplacementRecipeWindowPickReplaceeStep), "GetConsists")]
public static class ReplacementPickReplacee_GetConsists_Patch
{
	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
	{
		return OwnVehiclesOnly.Substitute(instructions, original);
	}
}

[HarmonyPatch(typeof(CreateVehicleReplacementRecipeWindowPickRoutesStep), "FillItems")]
public static class ReplacementPickRoutes_FillItems_Patch
{
	private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
	{
		return OwnVehiclesOnly.Substitute(instructions, original);
	}
}
