using System;
using VoxelTycoon;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Эвакуация машины в депо: поиск машины и возврат денег, если эвакуация не удалась.
internal static class TowIntentSteps
{
	internal static Vehicle FindVehicle(int vehicleId)
	{
		// O(1) из глобального словаря юнитов менеджера (тот же объект, что и в списках компаний);
		// чужой id бросает KeyNotFoundException — отсутствие машины здесь штатный случай (reject выше по вызову)
		try
		{
			return LazyManager<TrackUnitManager>.Current.FindById(vehicleId) as Vehicle;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TowIntentSteps.FindVehicle", swallowed);
			return null;
		}
	}

	internal static void RefundFailedCharge(Company chargedCompany, double chargedTowPrice)
	{
		if (chargedCompany != null && chargedTowPrice > 0.0)
		{
			try
			{
				chargedCompany.AddMoney(chargedTowPrice, BudgetItem.Vehicles, true);
				MpLog.Info($"TOW: refunded {chargedTowPrice:F0} after failed tow");
			}
			catch (Exception refundError)
			{
				MpLog.Error($"TOW refund failed: {refundError.Message}");
			}
		}
	}
}
