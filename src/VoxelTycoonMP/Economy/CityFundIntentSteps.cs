using System;
using VoxelTycoon;
using VoxelTycoon.Cities;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Финансирование роста города: списать деньги и вызвать игру; при сбое — вернуть деньги.
internal static class CityFundIntentSteps
{
	internal static void ChargeAndFund(City city, CityDemand selectedDemand, Company payingCompany, double fundingCost)
	{
		// запись раньше списания: AddMoney сначала меняет баланс и только потом может упасть
		MutationJournal.NoteMoney(fundingCost, payingCompany.Id, (byte)BudgetItem.Other);
		payingCompany.AddMoney(0.0 - fundingCost, BudgetItem.Other, true);
		// H-5: Fund() не имеет инверсии в MutationJournal; если он бросит после
		// частичной мутации города, Failed обязан уйти в taint, а не в «честный» откат.
		MutationJournal.NoteUncovered("city fund; not invertible");
		try
		{
			if (selectedDemand != null)
			{
				selectedDemand.Fund();
			}
			else
			{
				city.Fund();
			}
		}
		catch (Exception fundingError)
		{
			// списание уже прошло: Fund() бросил -> вернуть деньги, иначе они терялись
			// при применённом отсутствии фондирования. Дедуп-запись EconomyRouter.Post
			// уже сделана вызывающим ДО мутации («дедуп до мутаций»: иначе повторная
			// доставка того же opSeq списывала бы деньги дважды), так что её ретрай
			// подавится как dup и фондирование по этой операции не применится никогда:
			// деньги целы, вызывающий отвечает Reject("apply_error"), игрок нажмёт
			// заново — новый opSeq пройдёт дедуп. Осознанная плата за идемпотентность.
			try
			{
				payingCompany.AddMoney(fundingCost, BudgetItem.Other, true);
			}
			catch (Exception swallowed)
			{
				MpLog.WorldFault("CityFundIntentSteps.ChargeAndFund: payingCompany.AddMoney", swallowed);
			}
			throw new Exception($"Fund() failed after charge: {fundingError.Message}", fundingError);
		}
	}
}
