using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools.Remover;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Возврат за снос, который хост применяет по операции сноса (снос гостя или свой, восстановленный
// краш-реплеем): как в одиночной игре. Хост применял снос без денежной операции — возврат за
// своё здание не начислялся, а подсказка «+60 000» у гостя затиралась авторитарной
// синхронизацией баланса. Сумма — формула игры для СВОЕЙ постройки (RemoveHelper.GetRemovePrice):
// часть цены с множителем мира после постройки, вся цена сразу после постройки.
// Возврат получает владелец снесённого: в «вместе» это общая компания, в раздельном режиме
// сносить чужое хост не допускает. Поэтому же возврат восстанавливается и в краш-реплее,
// где актора операции уже нет
internal static class DemolitionRefund
{
	/// <summary>Возврат по каждой постройке списка; считается до удаления, пока постройки живы.</summary>
	internal static List<(Building Building, Company Owner, double Amount)> Of(Building[] removed)
	{
		var refunds = new List<(Building Building, Company Owner, double Amount)>();
		if (removed == null)
		{
			return refunds;
		}
		// каждая постройка — один раз: повтор ссылки в сообщении давал бы повторный возврат
		// за тот же снос (батч-резолв ставит один экземпляр в каждую повторную ссылку)
		var counted = new HashSet<Building>();
		var countedCrossings = new HashSet<object>();
		for (int i = 0; i < removed.Length; i++)
		{
			Building building = removed[i];
			Company owner = building?.Company;
			if (building == null || !counted.Add(building))
			{
				continue;
			}
			// до проверки владельца: городская дорога ничья, но переезд через рельсы игрока оплатил он
			double crossingRefund = CrossingRefundOf(building, countedCrossings, out Company payer);
			if (crossingRefund > 0.0)
			{
				refunds.Add((building, payer, crossingRefund));
			}
			if (owner == null)
			{
				continue;
			}
			double amount = RefundOf(building, building.Price);
			if (building is Rail rail)
			{
				double electrification = rail.Electrified ? RefundOf(rail, rail.ElectrificationPrice) : 0.0;
				RailElectrification.NoteRefund(rail, electrification);
				amount += electrification;
			}
			if (amount > 0.0)
			{
				refunds.Add((building, owner, amount));
			}
		}
		return refunds;
	}

	// Начисляет возврат только за постройки, которые действительно снесены. Запись в журнал
	// мутаций позволяет откатить возврат вместе с операцией
	internal static void Pay(List<(Building Building, Company Owner, double Amount)> refunds)
	{
		var paid = new List<Company>();
		for (int i = 0; i < refunds.Count; i++)
		{
			Company owner = refunds[i].Owner;
			if (paid.Contains(owner))
			{
				continue;
			}
			paid.Add(owner);
			double sum = 0.0;
			for (int j = i; j < refunds.Count; j++)
			{
				if (ReferenceEquals(refunds[j].Owner, owner) && BuildCapture.IsRemovalComplete(refunds[j].Building))
				{
					sum += refunds[j].Amount;
				}
			}
			if (sum <= 0.0)
			{
				continue;
			}
			// в журнале мутаций сумма — то, что списано с компании: откат возвращает её.
			// Возврат начисляется, поэтому в журнал уходит он же с обратным знаком — откат
			// забирает возврат, а не начисляет его второй раз
			MutationJournal.NoteMoney(0.0 - sum, owner.Id);
			owner.AddMoney(sum, BudgetItem.Buildings, important: false);
			if (LiveTest.Active)
			{
				MpLog.Info(FormattableString.Invariant($"LIVETEST-REFUND host_refund={sum:F2} balance_after={owner.Money:F2}"));
			}
		}
	}

	private static double CrossingRefundOf(Building building, HashSet<object> counted, out Company payer)
	{
		payer = null;
		try
		{
			return LevelCrossings.RefundFor(building, counted, out payer);
		}
		catch (Exception ex)
		{
			MpLog.Error($"DemolitionRefund: refund for a level crossing is not computed: {ex.Message}");
			return 0.0;
		}
	}

	// Формула игры для своей постройки, со знаком возврата. На хосте «текущей» обычно другая
	// компания, и без scoped-подмены игра вернула бы цену со знаком платы (как за чужую)
	private static double RefundOf(Building building, double price)
	{
		IDisposable scope = null;
		try
		{
			scope = ScopedCompany.Push(building.Company);
			return 0.0 - RemoveHelper.GetRemovePrice(building.Company, building.BuildTime, price);
		}
		catch (Exception ex)
		{
			MpLog.Error($"DemolitionRefund: refund for a demolished building is not computed: {ex.Message}");
			return 0.0;
		}
		finally
		{
			scope?.Dispose();
		}
	}
}
