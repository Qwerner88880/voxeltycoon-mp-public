using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Контракты: приём ресурса зданием Заказчика от другой компании учитывается для
// удовлетворённости. Источник — машина, склад или станционный буфер; компания-владелец
// источника = Поставщик, компания здания-получателя = Заказчик.
[HarmonyPatch(typeof(ItemStorage), "TryAcceptTransaction")]
public static class ItemStorage_TryAcceptTransaction_Contract_Patch
{
	private static bool Prefix(object parent, NodeStoragePair source, IStorageTransaction transaction, ref bool __result,
		out ContractDelivery.State __state)
	{
		__state = default;
		try
		{
			var building = parent as Building;
			if (building != null && !ContractDelivery.Allow(building, source, transaction, out __state))
			{
				__result = false;
				return false;
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ItemStorage_TryAcceptTransaction_Contract_Patch.Prefix", swallowed);
		}
		return true;
	}

	private static void Postfix(bool preview, bool __result, ContractDelivery.State __state)
	{
		if (__result && !preview)
		{
			ContractDelivery.Record(__state);
		}
	}
}
