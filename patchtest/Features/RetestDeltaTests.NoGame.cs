using System;
using System.IO;
using System.Linq;

namespace PatchTest;

// Проверки, которым не нужны файлы игры: их же собирает hosttest и запускает GitHub.
internal static partial class RetestDeltaTests
{
    /// <summary>Только проверки этого файла; полный набор — Run().</summary>
    public static int RunWithoutGame()
    {
        _failed = 0;
        SourceGuards_E05_E07_E08_H4_H5();
        return _failed;
    }

    private static int _failed;

    private static void Check(string name, bool ok, string detail = null)
    {
        Console.WriteLine((ok ? "  PASS  " : "  FAIL  ") + name + (detail != null ? " :: " + detail : ""));
        if (!ok) _failed++;
    }

    // ===================== light source / lifecycle guards =====================

    private static string ReadSrc(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            string root = dir;
            string candidate = Path.Combine(new[] { root }.Concat(parts).ToArray());
            if (Directory.Exists(Path.Combine(root, "src", "VoxelTycoonMP"))) return File.ReadAllText(candidate);
            var parent = Directory.GetParent(dir);
            dir = parent?.FullName;
        }
        throw new DirectoryNotFoundException("repo root not found");
    }

    private static void SourceGuards_E05_E07_E08_H4_H5()
    {
        string uiCity = ReadSrc("src", "VoxelTycoonMP.Ui", "Windows", "PlayersWindow", "PlayersWindow.Contracts.City.cs");
        string ui = ReadSrc("src", "VoxelTycoonMP.Ui", "Windows", "PlayersWindow", "PlayersWindow.Contracts.cs");
        int toHostCalls = CountOf(uiCity + ui, "CityIdMap.ToHost(");
        int claimReads = CountOf(uiCity + ui, "CityClaimCompany(");
        bool rawLeft = uiCity.Contains("CityClaimCompany(demand.City.Id") || ui.Contains("CityClaimCompany(deal.City.Id");
        Check("E-05: all 3 CityClaimCompany reads use CityIdMap.ToHost and no raw id remains",
            toHostCalls == 3 && claimReads == 3 && !rawLeft, $"toHostCalls={toHostCalls} claimReads={claimReads} rawLeft={rawLeft}");

        string migration = ReadSrc("src", "VoxelTycoonMP", "Core", "Session", "ModeMigration.cs");
        int doneIdx = migration.IndexOf("_current.State = MigrationState.Done;", StringComparison.Ordinal);
        int rebindIdx = migration.IndexOf("RebindJournalAfterMigration(migrationSlot);", StringComparison.Ordinal);
        int unblockIdx = migration.IndexOf("_mutationsBlocked = false;", doneIdx, StringComparison.Ordinal);
        Check("E-07: journal rebind is called after State=Done and before mutations unblocked in Begin",
            doneIdx > 0 && rebindIdx > doneIdx && unblockIdx > rebindIdx, $"done={doneIdx} rebind={rebindIdx} unblock={unblockIdx}");

        string update = ReadSrc("src", "VoxelTycoonMP", "ModEntry", "ModEntry.Update.cs");
        int solo = update.IndexOf("SessionController.Role == SessionRole.Off && CompanyRegistry.IsSeparate", StringComparison.Ordinal);
        string soloBlock = solo >= 0 ? update.Substring(solo, Math.Min(400, update.Length - solo)) : "";
        Check("E-08: solo branch calls TickSoloContracts + ContractBadges.Tick; TickSoloContracts calls TickHost+NotifyChanges",
            soloBlock.Contains("TickSoloContracts();") && soloBlock.Contains("ContractBadges.Tick();")
            && update.Contains("ContractRegistry.TickHost();") && update.Contains("ContractSync.NotifyChanges();"));

        string intents = ReadSrc("src", "VoxelTycoonMP", "ModEntry", "ModEntry.Intents.cs")
            + ReadSrc("src", "VoxelTycoonMP", "Economy", "DeviceIntents.cs")
            + ReadSrc("src", "VoxelTycoonMP", "Economy", "StorageLinkIntents.cs")
            + ReadSrc("src", "VoxelTycoonMP", "Economy", "MoneyIntents.cs")
            + ReadSrc("src", "VoxelTycoonMP", "Vehicles", "VehicleIntents.cs")
            + ReadSrc("src", "VoxelTycoonMP", "Vehicles", "ReplacementSettingsIntents.cs");
        string citySteps = ReadSrc("src", "VoxelTycoonMP", "Economy", "CityFundIntentSteps.cs");
        string hq = Slice(intents, "static void HandleHqUpgradeIntent", "static void HandleLoanIntent");
        int catchHq = hq.IndexOf("catch (Exception ex)", StringComparison.Ordinal);
        string hqCatch = catchHq >= 0 ? hq.Substring(catchHq) : "";
        Check("H-4 source: NoteUncovered before Upgrade, mutated set before call, catch uses Fail not Reject",
            hq.IndexOf("NoteUncovered(\"hq upgrade; not invertible\")", StringComparison.Ordinal) is int nu && nu >= 0
            && nu < hq.IndexOf("headquarters.Upgrade()", StringComparison.Ordinal)
            && hq.IndexOf("mutated = true;", StringComparison.Ordinal) < hq.IndexOf("headquarters.Upgrade()", StringComparison.Ordinal)
            && hqCatch.Contains("if (mutated)")
            && hqCatch.Contains("MpOpContext.Fail(\"apply_error\", \"HandleHqUpgradeIntent\", ex)")
            && hqCatch.IndexOf("MpOpContext.Fail(\"apply_error\"", StringComparison.Ordinal)
                < hqCatch.IndexOf("MpOpContext.Reject(\"apply_error\")", StringComparison.Ordinal));
        string fund = Slice(intents, "static void HandleCityFundIntent", "private static double FundingPriceOf");
        int catchFund = fund.IndexOf("catch (Exception ex)", StringComparison.Ordinal);
        string fundCatch = catchFund >= 0 ? fund.Substring(catchFund) : "";
        Check("H-5 source: NoteUncovered before Fund(), fundingStarted before ChargeAndFund, catch Fail when started",
            citySteps.IndexOf("NoteUncovered(\"city fund; not invertible\")", StringComparison.Ordinal)
                < citySteps.IndexOf("selectedDemand.Fund()", StringComparison.Ordinal)
            && fund.IndexOf("fundingStarted = true;", StringComparison.Ordinal) is int fs && fs >= 0
            && fs < fund.IndexOf("CityFundIntentSteps.ChargeAndFund(", StringComparison.Ordinal)
            && fundCatch.Contains("if (fundingStarted)") && fundCatch.Contains("MpOpContext.Fail(\"apply_error\", \"HandleCityFundIntent\", ex)"));
    }

    private static int CountOf(string text, string needle)
    {
        int n = 0, i = 0;
        while ((i = text.IndexOf(needle, i, StringComparison.Ordinal)) >= 0) { n++; i += needle.Length; }
        return n;
    }

    private static string Slice(string text, string from, string to)
    {
        int a = text.IndexOf(from, StringComparison.Ordinal);
        if (a < 0) return "";
        int b = text.IndexOf(to, a, StringComparison.Ordinal);
        return b > a ? text.Substring(a, b - a) : text.Substring(a);
    }
}
