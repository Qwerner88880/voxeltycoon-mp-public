using HarmonyLib;
using VoxelTycoon.Electricity;

namespace VoxelTycoonMP.Patches;

// Постройка и снос провода идут через WireSync: проверка на клиенте, сообщение хосту.
[HarmonyPatch(typeof(Wire), "Apply")]
public static class Wire_Apply_Patch
{
	private static bool Prefix(ref Wire __instance, out bool __state)
	{
		__state = false;
		bool runOriginal = WireSync.ApplyPrefix(ref __instance, ref __state);
		return runOriginal;
	}

	// Finalizer, а не Postfix: при исключении в оригинале (Apply — два последовательных
	// ApplyWire, game_full Wire.cs:28-32) Harmony пропускает Postfix, и провод хоста
	// не попадал ни в летопись, ни в бродкаст. Finalizer — finally-семантика: без
	// параметра Exception исключение оригинала продолжает лететь как раньше
	private static void Finalizer(ref Wire __instance, bool __state)
	{
		if (__state)
		{
			WireSync.ApplyPostfix(ref __instance, __state);
		}
	}
}
