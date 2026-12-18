using HarmonyLib;
using VoxelTycoon.Tracks.Rails;

namespace VoxelTycoonMP.Patches;

// Постройка сигнала идёт через SignalSync: проверка на клиенте, сообщение хосту.
[HarmonyPatch(typeof(RailSignal), "Build")]
public static class RailSignal_Build_Patch
{
	private static bool _pendingSend;

	private static bool Prefix(RailSignal __instance)
	{
		bool send = false;
		bool runOriginal = SignalSync.BuildPrefix(__instance, ref send);
		_pendingSend = send;
		return runOriginal;
	}

	private static void Postfix(RailSignal __instance)
	{
		if (_pendingSend)
		{
			SignalSync.BuildPostfix(__instance);
			_pendingSend = false;
		}
	}
}
