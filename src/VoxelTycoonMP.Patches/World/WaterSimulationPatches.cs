using HarmonyLib;
using VoxelTycoon;
using VoxelTycoonMP;

namespace VoxelTycoonMP.Patches;

// Фоновые расчёты воды и лавы идут в каждом процессе. Клиент их не запускает: результаты
// придут от хоста через TerrainSync (WaterFill/TunnelFlood/LavaSolidify).
// Отключаются только сами расчёты, а не весь WorldManager.OnUpdate: он же каждый кадр передаёт
// шейдеру высоту лавы. Без неё лава для шейдера «стоит» на нуле, и низкая земля у гостя
// светится жёлтым. Классы игры internal, поэтому цель названа строкой.
[HarmonyPatch("VoxelTycoon.WaterFillSimulation", "Update", MethodType.Normal)]
public static class WaterFillSimulation_ClientSkip_Patch
{
	private static bool Prefix()
	{
		return !WaterSimulationSync.SkipClientSimulation();
	}
}

[HarmonyPatch("VoxelTycoon.LavaCoolingSimulation", "Update", MethodType.Normal)]
public static class LavaCoolingSimulation_ClientSkip_Patch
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
