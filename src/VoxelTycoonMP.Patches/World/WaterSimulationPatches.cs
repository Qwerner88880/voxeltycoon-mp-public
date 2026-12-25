using HarmonyLib;
using VoxelTycoon;
using VoxelTycoonMP;

namespace VoxelTycoonMP.Patches;

// Фоновые симуляции нового обновления идут в каждом процессе. Клиент их не запускает:
// WorldManager.OnUpdate — их единственный владелец (оба Update вызываются только отсюда).
// Результаты придут от хоста через TerrainSync (WaterFill/TunnelFlood/LavaSolidify).
// Клиент жертвует только косметическими Shader.SetGlobalFloat/Counters этого OnUpdate.
[HarmonyPatch(typeof(WorldManager), "OnUpdate")]
public static class WorldManager_ClientNoWaterSimulation_Patch
{
	private static bool Prefix()
	{
		return !WaterSimulationSync.SkipClientSimulation();
	}
}

[HarmonyPatch(typeof(WorldManager), "FillWater", new[] { typeof(Xz), typeof(int) })]
public static class WorldManager_FillWater_Patch
{
	private static void Postfix(Xz xz, int height)
	{
		TerrainSync.RecordHostAutomatic(TerrainSync.Op.WaterFill, xz.X, height, xz.Z);
	}
}

[HarmonyPatch(typeof(WorldManager), "MarkTunnelWaterDirty", new[] { typeof(Xyz) })]
public static class WorldManager_MarkTunnelWaterDirty_Patch
{
	private static void Postfix(Xyz xyz)
	{
		TerrainSync.RecordHostAutomatic(TerrainSync.Op.TunnelFlood, xyz.X, xyz.Y, xyz.Z);
	}
}

[HarmonyPatch(typeof(WorldManager), "SolidifyLava", new[] { typeof(Xyz) })]
public static class WorldManager_SolidifyLava_Patch
{
	private static void Postfix(Xyz xyz)
	{
		TerrainSync.RecordHostAutomatic(TerrainSync.Op.LavaSolidify, xyz.X, xyz.Y, xyz.Z);
	}
}
