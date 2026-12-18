using HarmonyLib;
using VoxelTycoon;

namespace VoxelTycoonMP.Patches;

// Выход хоста через Helper.Quit (игровое меню, главное меню, GoBack): перед выходом
// сохраняем партию и штатно закрываем сессию. Prefix возвращает false, если чекпоинт
// невозможен или не записался, — тогда исходный Quit не выполняется и игра остаётся открытой.
[HarmonyPatch(typeof(Helper), "Quit")]
public static class Helper_Quit_Patch
{
	private static bool Prefix()
	{
		return ModEntry.CanQuitApplication();
	}
}
