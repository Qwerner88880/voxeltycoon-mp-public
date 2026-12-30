using System;
using System.IO;

namespace PatchTest;

// Проверки, которым не нужны файлы игры: их же собирает hosttest и запускает GitHub.
internal static partial class EconReplayTests
{
    /// <summary>Только проверки этого файла; полный набор — Run().</summary>
    public static int RunWithoutGame()
    {
        _failed = 0;
        SourceGuards();
        return _failed;
    }

    private static int _failed;

    private static void Check(string name, bool ok, string detail = null)
    {
        if (ok)
        {
            Console.WriteLine("  PASS  " + name + (detail != null ? " :: " + detail : ""));
        }
        else
        {
            _failed++;
            Console.WriteLine("  FAIL  " + name + (detail != null ? " :: " + detail : ""));
        }
    }

    private static void SourceGuards()
    {
        string contracts = ReadSource("src", "VoxelTycoonMP", "Contracts", "ContractRegistry.cs");
        string intents = ReadSource("src", "VoxelTycoonMP", "ModEntry", "ModEntry.Intents.cs")
            + ReadSource("src", "VoxelTycoonMP", "Economy", "DeviceIntents.cs")
            + ReadSource("src", "VoxelTycoonMP", "Economy", "StorageLinkIntents.cs")
            + ReadSource("src", "VoxelTycoonMP", "Economy", "MoneyIntents.cs")
            + ReadSource("src", "VoxelTycoonMP", "Vehicles", "VehicleIntents.cs")
            + ReadSource("src", "VoxelTycoonMP", "Vehicles", "ReplacementSettingsIntents.cs");
        string economy = ReadSource("src", "VoxelTycoonMP", "Economy", "EconomyIntents.cs");
        string journal = ReadSource("src", "VoxelTycoonMP", "Core", "Journal", "OpJournal.cs");
        string context = ReadSource("src", "VoxelTycoonMP", "Core", "Pipeline", "MpOpContext.cs");

        int existsAt = contracts.IndexOf("reason = \"contract_exists\"", StringComparison.Ordinal);
        int replayGateAt = contracts.IndexOf("if (replay)", StringComparison.Ordinal);
        int banAt = contracts.IndexOf("reason = \"contract_banned\"", StringComparison.Ordinal);
        int rightAt = contracts.IndexOf("reason = \"contract_first_right\"", StringComparison.Ordinal);
        Check("SOURCE: contract sign keeps structural checks before the replay return",
            existsAt >= 0 && replayGateAt > existsAt && banAt > replayGateAt && rightAt > replayGateAt
            && contracts.Contains("OperationNow()")
            && contracts.Contains("MpOpContext.JournalOpTimeDaysOrNull"),
            $"exists={existsAt} replay={replayGateAt} ban={banAt} right={rightAt}");
        Check("SOURCE: contract replay skips only time/state gates; live satisfaction gate remains",
            contracts.Contains("if (!replay && contract.Satisfaction < RenewMinSatisfaction)")
            && contracts.Contains("ExpireOverdueReplayContracts(customerGuid, itemId, replayNow.Value)")
            && contracts.Contains("ResolvePenalty()")
            && contracts.Contains("MpOpContext.JournalOpPriceOrNull"));
        Check("SOURCE: loan replay skips CanBorrow/CanRepay only when ReplayingJournal",
            intents.Contains("if (!ModEntry.ReplayingJournal)")
            && intents.Contains("LoanRules.ValidateBorrow(count, company.LoanCount, company.MaxLoanCount)")
            && intents.Contains("LoanRules.ValidateRepay(count, company.LoanCount, company.Money, company.LoanStep)"));
        Check("SOURCE: HQ replay bypasses CanUpgrade via SetLevel while live uses Upgrade",
            intents.Contains("!ModEntry.ReplayingJournal && !headquarters.CanUpgrade()")
            && intents.Contains("headquarters.SetLevel(headquarters.Level + 1)")
            && intents.Contains("headquarters.Upgrade()"));
        Check("SOURCE: city fund replay skips AcceptsFunding and uses recorded price",
            intents.Contains("FundingPriceOf(replay, recordedPrice, () => selectedDemand.FundPrice)")
            && intents.Contains("FundingGateOpen(replay, selectedDemand.AcceptsFunding)")
            && intents.Contains("FundingGateOpen(replay, city.AcceptsFunding)")
            && intents.Contains("NoteFundingPrice(replay, fundingCost)")
            && intents.Contains("MpOpContext.JournalOpPriceOrNull"));
        Check("SOURCE: region unlock/extra license use recorded price instead of re-inflating",
            economy.Contains("RegionPriceForOperation(region)")
            && economy.Contains("ApplyExtraLicense(msg, regionPrice)")
            && economy.Contains("ChargeRegionPrice(msg, regionPrice)")
            && economy.Contains("MpOpContext.JournalOpPriceOrNull ?? region.Price")
            && !economy.Contains("HasEnoughMoney(region.Price)")
            && !economy.Contains("AddMoney(0.0 - region.Price"));
        Check("SOURCE: local journal header persists op time/price and parses them back",
            journal.Contains("TimeDays = actor.TimeDays")
            && journal.Contains("Price = actor.Price")
            && journal.Contains("TryExtractHeaderNumbers")
            && journal.Contains("TimeDays = loaded.TimeDays")
            && journal.Contains("Price = loaded.Price")
            && context.Contains("NoteJournalOpTime")
            && context.Contains("JournalOpTimeDaysOrNull")
            && context.Contains("JournalOpPriceOrNull")
            && context.Contains("ResetJournalMeta"));
    }

    private static string ReadSource(params string[] parts)
    {
        string path = Path.Combine(FindRoot(), Path.Combine(parts));
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    private static string FindRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir, "src", "VoxelTycoonMP.csproj")))
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir);
        }
        return Directory.GetCurrentDirectory();
    }
}
