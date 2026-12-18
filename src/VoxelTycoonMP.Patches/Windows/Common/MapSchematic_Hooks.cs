using HarmonyLib;
using VoxelTycoon;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Patches;

/// <summary>Схематичная карта: единственные точки изменения рельефа/покрова и сетки
/// построек игры. Постфиксы только помечают клетку — перекраска идёт в тике карты.</summary>
[HarmonyPatch(typeof(WorldManager), "MarkVoxelDirty")]
public static class WorldManager_MarkVoxelDirty_MapPatch
{
	private static void Postfix(Xz xz)
	{
		MapSchematic.NoteVoxelDirty(xz);
	}
}

[HarmonyPatch(typeof(WorldManager), "SetBuildingList")]
public static class WorldManager_SetBuildingList_MapPatch
{
	private static void Postfix(Xyz xyz)
	{
		MapSchematic.NoteBuildingsChanged(xyz);
	}
}
