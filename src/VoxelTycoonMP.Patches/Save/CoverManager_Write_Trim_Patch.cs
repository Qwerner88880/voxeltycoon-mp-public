using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Serialization;

namespace VoxelTycoonMP.Patches;

// Сейв для входа клиента: заплатки покрытия без тех, что игра создаст сама (TerrainTrim).
[HarmonyPatch(typeof(CoverManager), "Write")]
public static class CoverManager_Write_Trim_Patch
{
	private static bool Prefix(CoverManager __instance, StateBinaryWriter writer)
	{
		return !TerrainTrim.TryWriteCover(__instance, writer);
	}
}
