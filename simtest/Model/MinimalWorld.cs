using System;
using System.Collections.Generic;
using System.Linq;
using VoxelTycoonMP;

namespace SimTest;

/// <summary>Маленькая модель мира хоста: деньги и долг компаний и несколько клеток. Это не игра: цены и правила
/// расхода придуманы, настоящие здесь только правила займа (LoanRules).</summary>
internal sealed class MinimalWorld
{
    public const int LoanStep = 100;

    public const int MaxLoans = 10;

    public const int NoMoney = 7;

    private readonly Dictionary<string, long> _values = new();

    public IReadOnlyDictionary<string, long> Values => _values;

    public static string Money(int company) => $"company:{company}:money";

    public static string Loans(int company) => $"company:{company}:loans";

    public void Set(string key, long value) => _values[key] = value;

    public long Get(string key) => _values.TryGetValue(key, out long value) ? value : 0;

    /// <summary>Выполнить команду. 0 — выполнена, иначе причина отказа, и мир не тронут.</summary>
    public int Apply(int company, Command command, List<KeyValuePair<string, long>> changes)
    {
        string money = Money(company), loans = Loans(company);
        int count = (int)command.Amount;
        switch (command.Op)
        {
            case "earn":
                Change(money, Get(money) + command.Amount, changes);
                return 0;
            case "spend":
            case "spendLater":
                if (Get(money) < command.Amount)
                {
                    return NoMoney;
                }
                Change(money, Get(money) - command.Amount, changes);
                return 0;
            case "borrow":
                if (LoanRules.ValidateBorrow(count, (int)Get(loans), MaxLoans) is string borrowRefusal)
                {
                    return RejectReasons.IdOf(borrowRefusal);
                }
                Change(loans, Get(loans) + count, changes);
                Change(money, Get(money) + count * LoanStep, changes);
                return 0;
            case "repay":
                if (LoanRules.ValidateRepay(count, (int)Get(loans), Get(money), LoanStep) is string repayRefusal)
                {
                    return RejectReasons.IdOf(repayRefusal);
                }
                Change(loans, Get(loans) - count, changes);
                Change(money, Get(money) - count * LoanStep, changes);
                return 0;
            case "cell":
                Change($"cell:{command.Cell}", command.Amount, changes);
                return 0;
            default:
                throw new SimFailure("INVALID_INPUT", command.Op, "the model does not know this action");
        }
    }

    private void Change(string key, long value, List<KeyValuePair<string, long>> changes)
    {
        _values[key] = value;
        changes.Add(new(key, value));
    }
}

internal static class RejectReasons
{
    public static int IdOf(string reason) => reason == "loan_limit_reached" ? 8 : throw new ArgumentException(reason);
}
