namespace VoxelTycoonMP;

// Префлайт LoanIntent до мутаций. Ваниль проверяет только половину инварианта:
// Company.CanRepay смотрит лишь на деньги (Money >= LoanStep * count), а
// Company.Repay не проверяет count <= LoanCount — поэтому второй возврат
// (двойной клик до MoneySync / два игрока в coop) уводил LoanCount в минус.
// Company.CanBorrow ограничивает только верхнюю границу (и может переполниться
// на int-вычитании при огромном count из изменённого клиента).
public static class LoanRules
{
	private const string LimitReachedReason = "loan_limit_reached";

	/// <summary>null — заём можно брать; иначе причина отказа для MpOpContext.Reject.
	/// Верхняя граница считается в long: (long)loanCount + count не переполняется,
	/// даже если клиент прислал int.MaxValue. Отрицательный LoanCount (испорченный
	/// старый сейв) не мешает брать заём: шаги только увеличивают счётчик к норме.</summary>
	public static string ValidateBorrow(int count, int loanCount, int maxLoanCount)
	{
		if (count <= 0)
		{
			return LimitReachedReason;
		}
		return (long)loanCount + count <= maxLoanCount ? null : LimitReachedReason;
	}

	/// <summary>null — возврат можно проводить; иначе причина отказа. Нужны и деньги
	/// (ванильный CanRepay), и count <= loanCount: это гарантирует LoanCount >= 0
	/// после Repay. Отрицательный/нулевой остаток возвращать нечего.</summary>
	public static string ValidateRepay(int count, int loanCount, double money, double loanStep)
	{
		if (count <= 0 || loanCount <= 0 || count > loanCount)
		{
			return LimitReachedReason;
		}
		return money >= loanStep * count ? null : LimitReachedReason;
	}
}
