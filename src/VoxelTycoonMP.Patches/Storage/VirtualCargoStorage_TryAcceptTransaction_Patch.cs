using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Tracks;

using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Приём груза на хосте засчитывается компании — владельцу машины, которая его привезла;
// этот же приём — граница поставки по контракту, если станция принадлежит Заказчику.
[HarmonyPatch(typeof(VirtualCargoStorage), "TryAcceptTransaction")]
public static class VirtualCargoStorage_TryAcceptTransaction_Patch
{
	private struct State
	{
		public IDisposable Scope;

		public ContractDelivery.State Delivery;
	}

	private static bool Prefix(VirtualCargoStorage __instance, NodeStoragePair source, IStorageTransaction transaction,
		ref bool __result, out State __state)
	{
		__state = default;
		try
		{
			var storage = source.Storage;
			var unit = storage as VehicleUnit;
			if (unit != null)
			{
				var vehicle = unit.Vehicle;
				__state.Scope = ScopedCompany.Push(vehicle.OrNull()?.Company);
			}
			if (!ContractDelivery.Allow(__instance.Building, source, transaction, out __state.Delivery))
			{
				__result = false;
				return false;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"VirtualCargoStorage_TryAcceptTransaction_Patch.Prefix failed: {ex.Message}");
		}
		return true;
	}

	private static void Postfix(bool preview, bool __result, State __state)
	{
		if (__result && !preview)
		{
			ContractDelivery.Record(__state.Delivery);
		}
	}

	private static void Finalizer(State __state)
	{
		__state.Scope?.Dispose();
	}
}
