using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Продажа груза магазину на хосте засчитывается компании, чья машина привезла груз; если
// груз пришёл не машиной (конвейер) — владельцу магазина. Раньше деньги всегда шли владельцу
// магазина (у городских магазинов это компания хоста), и выручка клиента с его машин
// оседала у хоста.
[HarmonyPatch(typeof(Store), "TryAcceptTransaction")]
public static class Store_TryAcceptTransaction_Patch
{
	private static void Prefix(Store __instance, NodeStoragePair source, out IDisposable __state)
	{
		__state = null;
		try
		{
			Company payee = (source.Storage as VehicleUnit)?.Vehicle?.Company;
			__state = ScopedCompany.Push(payee ?? __instance.Company);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"Store_TryAcceptTransaction_Patch.Prefix failed: {ex.Message}");
		}
	}

	private static void Finalizer(IDisposable __state)
	{
		__state?.Dispose();
	}
}
