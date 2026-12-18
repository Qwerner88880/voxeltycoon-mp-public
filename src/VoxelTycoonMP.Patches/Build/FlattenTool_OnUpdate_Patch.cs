using HarmonyLib;
using VoxelTycoon.Tools;

namespace VoxelTycoonMP.Patches;

// Отмечает, что сейчас работает инструмент выравнивания (для учёта цены правки рельефа).
[HarmonyPatch(typeof(FlattenTool), "OnUpdate")]
public static class FlattenTool_OnUpdate_Patch
{
	private static void Prefix()
	{
		TerrainSync.InFlattenTool = true;
	}

	// Флаг живёт только внутри вызова OnUpdate: FlattenTool.OnUpdate по декомпиляции
	// всегда возвращает false, поэтому прежний «InFlattenTool = !__result» защёлкивался
	// в true при первом использовании и уже не сбрасывался — NotePrice в 0,6-секундном
	// окне хватал и чужие платные операции. Платный ToolHelper.Execute флетчера зовётся
	// вложенно из OnUpdate (Flatten -> Execute), так что между кадрами и после закрытия
	// инструмента флаг обязан быть false. Finalizer — сбрасываем и при исключении.
	private static void Finalizer()
	{
		TerrainSync.InFlattenTool = false;
	}
}
