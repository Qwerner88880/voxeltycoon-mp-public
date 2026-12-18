using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Serialization;

namespace VoxelTycoonMP.Patches;

// Сейв для входа клиента: кэш рельефа пишется без записей, совпадающих с генератором (TerrainTrim).
[HarmonyPatch(typeof(WorldManager), "Write")]
public static class WorldManager_Write_Trim_Patch
{
	private static bool Prefix(WorldManager __instance, StateBinaryWriter writer)
	{
		return !TerrainTrim.TryWriteWorld(__instance, writer);
	}
}
