using System;
using VoxelTycoon;
using VoxelTycoon.Cities;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Запросы, двигающие деньги: кредит, финансирование города, улучшение штаб-квартиры.
public static class MoneyIntents
{
	public static void SendLoanIntent(bool borrow, int count)
	{
		try
		{
			// CanSubmitCommands обязателен: без него замороженный клиент (линк потерян)
			// отправлял заём в ретрай-очередь — «кредит из прошлого» применялся хостом
			// после реконнекта
			if (count > 0 && ModEntry.Net != null && ModEntry.Net.IsActive && !ModEntry.Net.IsHost && SessionController.CanSubmitCommands)
			{
				if (!Permissions.Check(Permissions.Finance, "mp_act_finance"))
				{
					return;
				}
				// LoanIntent перегружает общие поля NetMessage (PROTOCOL.md №68):
				// BuildPrice — флаг заёма (1 = borrow, 0 = repay), ResearchId — число шагов
				ModEntry.Net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.LoanIntent,
					BuildPrice = borrow ? 1 : 0,
					ResearchId = count,
					CompanyId = (byte)(Company.Current != null ? Company.Current.Id : 0)
				}));
				MpLog.Info($"LOAN intent: {(borrow ? "borrow" : "repay")} x{count}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendLoanIntent failed: {ex.Message}");
		}
	}

	internal static void HandleCityFundIntent(NetMessage msg, int requesterPeerKey)
	{
		bool fundingStarted = false;
		try
		{
			var city = CityOrNull(msg.CityId);
			if (city == null)
			{
				MpLog.Info($"FUND-DENIED: city not found {msg.CityId}");
				MpOpContext.Reject("city_not_found");
				return;
			}
			bool replay = ModEntry.ReplayingJournal;
			double? recordedPrice = replay ? MpOpContext.JournalOpPriceOrNull : null;

			CityDemand selectedDemand = null;
			double fundingCost;
			bool canAcceptFunding;
			if (msg.DemandItemId != 0)
			{
				var demandItem = CommandHelpers.FindItemById(msg.DemandItemId);
				if (demandItem != null)
				{
					var demands = city.Demands;
					selectedDemand = demands?.GetOrDefault(demandItem);
				}
				if (selectedDemand == null)
				{
					MpLog.Info($"FUND-DENIED: demand not found city={msg.CityId} item={msg.DemandItemId}");
					MpOpContext.Reject("city_demand_not_found");
					return;
				}
				fundingCost = FundingPriceOf(replay, recordedPrice, () => selectedDemand.FundPrice);
				canAcceptFunding = FundingGateOpen(replay, selectedDemand.AcceptsFunding);
			}
			else
			{
				fundingCost = FundingPriceOf(replay, recordedPrice, () => city.FundPrice);
				canAcceptFunding = FundingGateOpen(replay, city.AcceptsFunding);
			}
			if (!canAcceptFunding)
			{
				MpLog.Info($"FUND-DENIED: not accepting (city={msg.CityId} item={msg.DemandItemId})");
				MpOpContext.Reject("city_funding_not_available");
				return;
			}

			var payingCompany = CommandHelpers.CompanyOfActorOrFallback(msg.CompanyId);
			if (payingCompany == null && (CompanyRegistry.IsSeparate || ModEntry.ReplayingJournal))
			{
				MpLog.Info("FUND-DENIED: actor without company assignment");
				MpOpContext.Reject("no_company_assignment");
				return;
			}
			payingCompany ??= Company.Current;
			if (payingCompany == null || ModEntry.BalanceChecked && !payingCompany.HasEnoughMoney(fundingCost))
			{
				MpLog.Info($"FUND-DENIED: not enough money ({fundingCost:0.##}) for '{(payingCompany?.Name) ?? "?"}'");
				MpOpContext.Reject("not_enough_money");
				return;
			}
			NoteFundingPrice(replay, fundingCost);

			// дедуп до мутаций (эталон TrackSync/TerrainSync): ChargeAndFund раньше
			// выполнялся до Post, и повторная доставка списывала деньги дважды
			if (!EconomyRouter.Post(
				((long)ModEntry.NetSafeActorPlayerId() << 40) | MpOpContext.CurrentOpSeq,
				CompanyRegistry.ByGameId(payingCompany.Id)?.Guid,
				EconomyRouter.Category.Other,
				0.0 - fundingCost,
				msg.DemandItemId != 0 ? "store fund intent" : "city fund intent"))
			{
				MpLog.Info($"LEDGER dup suppressed: city fund city={msg.CityId} item={msg.DemandItemId}");
				return;
			}
			fundingStarted = true;
			CityFundIntentSteps.ChargeAndFund(city, selectedDemand, payingCompany, fundingCost);
			if (!ModEntry.ReplayingJournal)
			{
				// Краш-реплей идёт до BeginHosting: рассылать некому — не трогаем
				// Unity-зависимые flush-пути рассылки в реплее.
				MoneySync.FlushMoneySync();
				WorldStateSync.FlushNow();
			}
			MpLog.Info($"FUND applied: city={msg.CityId} item={msg.DemandItemId} price={fundingCost:0.##} by '{payingCompany.Name}'");
		}
		catch (Exception ex)
		{
			MpLog.Error($"HandleCityFundIntent failed: {ex.Message}");
			if (fundingStarted)
			{
				// H-5: Fund() мог успеть частично изменить город до throw; деньги
				// возвращены, но откат города невозможен — фиксируем partial/taint.
				MpOpContext.Fail("apply_error", "HandleCityFundIntent", ex);
			}
			else
			{
				MpOpContext.Reject("apply_error");
			}
		}
	}

	// CityManager.FindById на неизвестном номере бросает исключение
	private static City CityOrNull(int id)
	{
		var cities = Manager<CityManager>.Current.Cities;
		for (int i = 0; i < cities.Count; i++)
		{
			if (cities[i].Id == id)
			{
				return cities[i];
			}
		}
		return null;
	}

	// Цена финансирования: в реплее — записанная живая (население/инфляция откатаны),
	// без записи — считаем по текущему состоянию, как раньше.
	private static double FundingPriceOf(bool replay, double? recordedPrice, Func<double> livePrice)
	{
		if (replay && recordedPrice.HasValue)
		{
			return recordedPrice.Value;
		}
		return livePrice();
	}

	// AcceptsFunding (кулдаун/созревание города) — живое состояние мира, в реплее его
	// проверять нельзя: операция уже подтверждена хостом до падения.
	private static bool FundingGateOpen(bool replay, bool liveAvailable)
	{
		return replay || liveAvailable;
	}

	private static void NoteFundingPrice(bool replay, double fundingCost)
	{
		if (!replay && MpOpContext.CurrentOpSeq != 0)
		{
			MpOpContext.NoteJournalOpPrice(fundingCost);
		}
	}

	internal static void HandleHqUpgradeIntent(NetMessage msg, int requesterPeerKey)
	{
		bool mutated = false;
		try
		{
			var company = CommandHelpers.CompanyOfActorOrFallback(msg.HqCompanyId);
			var headquarters = company?.Headquarters;
			if (headquarters == null)
			{
				MpLog.Info("HQ-UPGRADE-DENIED: no company/HQ");
				MpOpContext.Reject("no_company_assignment");
			}
			else if (!ModEntry.ReplayingJournal && !headquarters.CanUpgrade())
			{
				MpLog.Info(
					$"HQ-UPGRADE-DENIED: CanUpgrade=false (value {company.Value:F0} < next "
						+ $"{headquarters.GetCompanyValue(headquarters.Level + 1):F0})");
				MpOpContext.Reject("hq_upgrade_not_available");
			}
			else
			{
				if (ModEntry.ReplayingJournal)
				{
					// Upgrade() внутри снова проверяет CanUpgrade по Company.Value, а в
					// реплее стоимость компании откатана к сейву — применяем подтверждённый
					// уровень напрямую, сохраняя живую проверку CanUpgrade в ветке выше.
					MutationJournal.NoteUncovered("hq upgrade; not invertible");
					mutated = true;
					headquarters.SetLevel(headquarters.Level + 1);
				}
				else
				{
					MutationJournal.NoteUncovered("hq upgrade; not invertible");
					mutated = true;
					headquarters.Upgrade();
					WorldStateSync.FlushNow();
				}
				MpLog.Info($"HQ-UPGRADE applied: company '{company.Name}' -> уровень {headquarters.Level}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"HandleHqUpgradeIntent: {ex.Message}");
			if (mutated)
			{
				// H-4: Level++ уже прошёл (или мог пройти до throw) — не выдавать
				// «честный Reject» без отката; NoteUncovered выше переведёт Failed в taint.
				MpOpContext.Fail("apply_error", "HandleHqUpgradeIntent", ex);
			}
			else
			{
				MpOpContext.Reject("apply_error");
			}
		}
	}

	internal static void HandleLoanIntent(NetMessage msg, int requesterPeerKey)
	{
		bool mutated = false;
		try
		{
			// перегруженные поля LoanIntent (см. SendLoanIntent): BuildPrice — флаг заёма,
			// ResearchId — число шагов
			bool isBorrow = msg.BuildPrice > 0.0;
			int count = msg.ResearchId;
			var company = CommandHelpers.CompanyOfActorOrFallback(msg.CompanyId);
			if (CompanyRegistry.IsSeparate && company == null)
			{
				MpLog.Info("LOAN-DENIED: actor without company assignment");
				MpOpContext.Reject("no_company_assignment");
				return;
			}
			if (!ModEntry.ReplayingJournal)
			{
				company ??= CompanyResolver.Resolve(msg.CompanyId);
			}
			if (company == null || count <= 0)
			{
				// молчаливый return резолвился как APPLIED и попадал в OpJournal,
				// хотя заём не применён — соседние invalid-ветки зовут Reject
				MpLog.Info($"LOAN-DENIED: invalid request (company={(company != null ? company.Name : "?")}, count={count})");
				MpOpContext.Reject("apply_error");
				return;
			}
			if (!ModEntry.ReplayingJournal)
			{
				var rejection = isBorrow
					? LoanRules.ValidateBorrow(count, company.LoanCount, company.MaxLoanCount)
					: LoanRules.ValidateRepay(count, company.LoanCount, company.Money, company.LoanStep);
				if (rejection != null)
				{
					MpLog.Info($"LOAN denied: {(isBorrow ? "borrow" : "repay")} x{count} for '{company.Name}' "
						+ $"(loanCount={company.LoanCount}, money={company.Money:F0})");
					MpOpContext.Reject(rejection);
					return;
				}
			}
			// дедуп до мутаций (эталон TrackSync/TerrainSync): результат Post раньше
			// игнорировался, и повторная доставка проводила заём дважды
			if (!EconomyRouter.Post(((long)ModEntry.NetSafeActorPlayerId() << 40) | MpOpContext.CurrentOpSeq, CompanyRegistry.ByGameId(company.Id)?.Guid,
				EconomyRouter.Category.Loan, isBorrow ? (company.LoanStep * count) : ((0.0 - company.LoanStep) * count),
				"loan intent"))
			{
				MpLog.Info($"LEDGER dup suppressed: loan intent company={company.Id} x{count}");
				return;
			}
			// игра меняет долг и только потом деньги: сбой между ними или позже, при закрытии команды, одними
			// деньгами не отменить
			MutationJournal.NoteUncovered("loan; not invertible");
			mutated = true;
			if (isBorrow)
			{
				company.Borrow(count);
			}
			else
			{
				company.Repay(count);
			}
			if (!ModEntry.ReplayingJournal)
			{
				// В реплее Net ещё не поднят: FlushMoneySync — no-op; пропускаем, чтобы
				// реплей не заходил в Unity-зависимый путь рассылки.
				MoneySync.FlushMoneySync();
			}
			MpLog.Info($"LOAN applied: {(isBorrow ? "borrow" : "repay")} x{count} for '{company.Name}'");
		}
		catch (Exception ex)
		{
			MpLog.Error($"HandleLoanIntent failed: {ex.Message}");
			if (mutated)
			{
				MpOpContext.Fail("apply_error", "HandleLoanIntent", ex);
			}
			else
			{
				MpOpContext.Reject("apply_error");
			}
		}
	}
}
