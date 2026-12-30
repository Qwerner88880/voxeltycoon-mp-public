using System;
using VoxelTycoonMP;

namespace PatchTest;

// Проверки, которым не нужны файлы игры: их же собирает hosttest и запускает GitHub.
internal static partial class ContractTests
{
    /// <summary>Только проверки этого файла; полный набор — Run().</summary>
    public static int RunWithoutGame()
    {
        _failed = 0;
        Rules();
        return _failed;
    }

    private static int _failed;

    private static void Rules()
    {
        // Контракты: заполненность, обычный ритм, порог сбоя графика
        Check("contract fill: full/half/empty factors",
            ContractMath.FillFactor(1f) == 1f && ContractMath.FillFactor(0.75f) == 1f
            && ContractMath.FillFactor(0.5f) == 0.5f && ContractMath.FillFactor(0.1f) == 0.25f);
        Check("contract typical interval: median of visits",
            System.Math.Abs(ContractMath.TypicalInterval(new System.Collections.Generic.List<double> { 0, 2, 4, 6, 8 }) - 2.0) < 1e-9);
        Check("contract typical interval: too few visits is unknown",
            ContractMath.TypicalInterval(new System.Collections.Generic.List<double> { 0, 2, 4 }) == 0.0);
        Check("contract schedule threshold: twice the interval, at least a day",
            ContractMath.ScheduleFailureThreshold(2.0) == 4.0 && ContractMath.ScheduleFailureThreshold(0.2) == 1.0);
    }

    private static void Check(string name, bool passed)
    {
        Console.WriteLine((passed ? "PASS " : "FAIL ") + name);
        if (!passed) _failed++;
    }
}
