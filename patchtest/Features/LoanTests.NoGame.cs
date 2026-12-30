using System;
using VoxelTycoonMP;

namespace PatchTest;

// Проверки, которым не нужны файлы игры: их же собирает hosttest и запускает GitHub.
internal static partial class LoanTests
{
    /// <summary>Только проверки этого файла; полный набор — Run().</summary>
    public static int RunWithoutGame()
    {
        _failed = 0;
        RulesMatrix();
        return _failed;
    }

    private static int _failed;

    private static void Check(string name, bool ok, string detail = null)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name + (detail != null ? " :: " + detail : ""));
        if (!ok)
        {
            _failed++;
        }
    }

    // ================= A. Чистые правила =================

    private static void RulesMatrix()
    {
        Check("rules: repay 1 из 1 при деньгах разрешён", LoanRules.ValidateRepay(1, 1, 50000.0, 25000.0) == null);
        Check("rules: repay 2 из 1 запрещён (иначе LoanCount=-1)",
            LoanRules.ValidateRepay(2, 1, 50000.0, 25000.0) == "loan_limit_reached");
        Check("rules: repay 1 из 0 запрещён", LoanRules.ValidateRepay(1, 0, 50000.0, 25000.0) != null);
        Check("rules: repay 1 из -1 (испорченный счётчик) запрещён",
            LoanRules.ValidateRepay(1, -1, 50000.0, 25000.0) != null);
        Check("rules: repay без денег запрещён (ванильный CanRepay сохранён)",
            LoanRules.ValidateRepay(1, 1, 24999.99, 25000.0) != null);
        Check("rules: repay ровно на все деньги разрешён", LoanRules.ValidateRepay(1, 1, 25000.0, 25000.0) == null);
        Check("rules: repay int.MaxValue при ∞-деньгах запрещён (count > LoanCount, без переполнения)",
            LoanRules.ValidateRepay(int.MaxValue, 1, double.PositiveInfinity, 25000.0) != null);
        Check("rules: repay с count<=0 запрещён",
            LoanRules.ValidateRepay(0, 5, 1e9, 25000.0) != null && LoanRules.ValidateRepay(-3, 5, 1e9, 25000.0) != null);

        Check("rules: borrow 10 из 0 при Max=10 разрешён", LoanRules.ValidateBorrow(10, 0, 10) == null);
        Check("rules: borrow 11 из 0 при Max=10 запрещён", LoanRules.ValidateBorrow(11, 0, 10) != null);
        Check("rules: borrow 1 из 10 при Max=10 запрещён", LoanRules.ValidateBorrow(1, 10, 10) != null);
        Check("rules: borrow int.MaxValue запрещён (без int-переполнения)",
            LoanRules.ValidateBorrow(int.MaxValue, 0, 10) != null);
        Check("rules: borrow 1 из -1 при Max=10 разрешён (лечит долг к 0)",
            LoanRules.ValidateBorrow(1, -1, 10) == null);
        Check("rules: borrow 11 из -1 при Max=10 разрешён (итог 10)",
            LoanRules.ValidateBorrow(11, -1, 10) == null);
        Check("rules: borrow 12 из -1 запрещён", LoanRules.ValidateBorrow(12, -1, 10) != null);
        Check("rules: borrow с count<=0 запрещён",
            LoanRules.ValidateBorrow(0, 0, 10) != null && LoanRules.ValidateBorrow(-1, 0, 10) != null);

        // Матрица: для всех count/loanCount применение разрешённого правила не даёт
        // отрицательный или сверхлимитный LoanCount.
        bool invariantOk = true;
        string bad = null;
        for (int loanCount = 0; loanCount <= 12 && invariantOk; loanCount++)
        {
            for (int count = -2; count <= 14; count++)
            {
                if (LoanRules.ValidateBorrow(count, loanCount, 10) == null && (loanCount + count < 0 || loanCount + count > 10))
                {
                    invariantOk = false;
                    bad = $"borrow {count} from {loanCount} -> {loanCount + count}";
                    break;
                }
                if (LoanRules.ValidateRepay(count, loanCount, 1e9, 25000.0) == null && (loanCount - count < 0 || loanCount - count > loanCount))
                {
                    invariantOk = false;
                    bad = $"repay {count} from {loanCount} -> {loanCount - count}";
                    break;
                }
            }
        }
        Check("rules: матрица принятых правил не даёт LoanCount < 0 или > MaxLoanCount", invariantOk, bad);
    }
}
