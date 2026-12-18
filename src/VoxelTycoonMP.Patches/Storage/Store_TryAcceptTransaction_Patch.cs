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
	private static void Prefix(Store __instance, NodeStoragePair source, IStorageTransaction transaction,
		bool preview, out IDisposable __state)
	{
		__state = null;
		try
		{
			Company payee = (source.Storage as VehicleUnit)?.Vehicle?.Company;
			__state = ScopedCompany.Push(payee ?? __instance.Company);
			if (!preview && __instance.Demand != null
				&& transaction is ItemTransaction itemTransaction
				&& itemTransaction.Item == __instance.Demand.Item
				&& __instance.Demand.SellClamped(1, preview: true) > 0)
			{
				ContractRegistry.RecordCitySupply(__instance.Demand, ContractDelivery.SourceCompany(source));
			}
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
