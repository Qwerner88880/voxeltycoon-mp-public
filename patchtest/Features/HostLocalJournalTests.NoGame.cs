using System;
using System.IO;

namespace PatchTest;

// Проверки, которым не нужны файлы игры: их же собирает hosttest и запускает GitHub.
internal static partial class HostLocalJournalTests
{
    /// <summary>Только проверки этого файла; полный набор — Run().</summary>
    public static int RunWithoutGame()
    {
        _failed = 0;
        SourceGuards();
        return _failed;
    }

    private static int _failed;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else
        {
            _failed++;
            Console.WriteLine("  FAIL  " + name);
        }
    }

    private static string FindRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            if (Directory.Exists(Path.Combine(dir, "src", "VoxelTycoonMP"))
                && Directory.Exists(Path.Combine(dir, "patchtest")))
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir);
        }
        throw new InvalidOperationException("repo root not found from " + AppContext.BaseDirectory);
    }

    // ================= 8. исходники: все заявленные пути подключены =================

    private static void SourceGuards()
    {
        string root = FindRoot();
        string Read(string relative) => File.ReadAllText(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));

        string helper = Read("src/VoxelTycoonMP/Core/Journal/HostLocalJournal.cs");
        Check("SOURCE: unified helper bumps WorldSeq and appends with trusted HostLocal actor",
            helper.Contains("OperationStreams.BumpWorldSeq()")
            && helper.Contains("OpJournal.Append(seq, MpJson.Serialize(message)")
            && helper.Contains("hostLocal: true")
            && helper.Contains("ModEntry.ReplayingJournal")
            && helper.Contains("MpOpContext.CurrentOpSeq != 0")
            && helper.Contains("net.IsActive && net.IsHost"));

        string borrow = Read("src/VoxelTycoonMP.Patches/Economy/Company/Company_Borrow_Patch.cs");
        string repay = Read("src/VoxelTycoonMP.Patches/Economy/Company/Company_Repay_Patch.cs");
        Check("SOURCE: Borrow/Repay Postfixes journal host-local LoanIntent",
            borrow.Contains("Postfix(Company __instance, int count)")
            && borrow.Contains("HostLocalJournal.Eligible") && borrow.Contains("HostLocalJournal.Append")
            && borrow.Contains("MsgType.LoanIntent") && borrow.Contains("BuildPrice = 1.0")
            && repay.Contains("Postfix(Company __instance, int count)")
            && repay.Contains("HostLocalJournal.Eligible") && repay.Contains("HostLocalJournal.Append")
            && repay.Contains("MsgType.LoanIntent") && repay.Contains("BuildPrice = 0.0"));

        string hq = Read("src/VoxelTycoonMP.Patches/Economy/Company/Headquarters_Upgrade_Patch.cs");
        string modEntry = Read("src/VoxelTycoonMP/ModEntry/ModEntry.cs");
        Check("SOURCE: HQ host-local Upgrade is patched, journaled and registered",
            hq.Contains("[HarmonyPatch(typeof(Headquarters), \"Upgrade\")]")
            && hq.Contains("HostLocalJournal.Eligible") && hq.Contains("HostLocalJournal.Append")
            && hq.Contains("MsgType.HqUpgradeIntent")
            && modEntry.Contains("typeof(Headquarters_Upgrade_Patch)"));

        string contracts = Read("src/VoxelTycoonMP/Contracts/ContractSync.cs");
        Check("SOURCE: ContractSync.Request journals successful host-local contract actions",
            contracts.Contains("string reason = Execute(")
            && contracts.Contains("if (reason == null && HostLocalJournal.Eligible)")
            && contracts.Contains("HostLocalJournal.Append(new NetMessage")
            && contracts.Contains("MsgType.ContractIntent")
            && contracts.Contains("ContractAction = action")
            && contracts.Contains("ContractCustomerGuid = customerGuid"));

        string growth = Read("src/VoxelTycoonMP.Patches/Windows/Cities/CityWindowOverviewTabGrowthCard_Fund_Patch.cs");
        string store = Read("src/VoxelTycoonMP.Patches/Windows/Storage/StoreWindowOverviewTabFooter_DoAction_Patch.cs");
        Check("SOURCE: City Fund and Store Fund Postfixes journal CityFundIntent",
            growth.Contains("Postfix(CityWindowOverviewTabGrowthCard __instance)")
            && growth.Contains("HostLocalJournal.Eligible") && growth.Contains("HostLocalJournal.Append")
            && growth.Contains("MsgType.CityFundIntent") && growth.Contains("CityId = CityIdMap.ToHost(city.Id)")
            && growth.Contains("DemandItemId = 0")
            && store.Contains("Postfix(StoreWindowOverviewTabFooter __instance)")
            && store.Contains("HostLocalJournal.Eligible") && store.Contains("HostLocalJournal.Append")
            && store.Contains("MsgType.CityFundIntent")
            && store.Contains("CityId = CityIdMap.ToHost(demand.City.Id)")
            && store.Contains("DemandItemId = demand.Item.AssetId"));

        string economy = Read("src/VoxelTycoonMP/Economy/EconomyIntents.cs");
        Check("SOURCE: host-local deposit slot purchase journals DepositSlotIntent",
            economy.Contains("if (!rejectViaContext && HostLocalJournal.Eligible)")
            && economy.Contains("HostLocalJournal.Append(new NetMessage")
            && economy.Contains("MsgType.DepositSlotIntent")
            && economy.Contains("DepositSlotDepositId = depositId")
            && economy.Contains("\"deposit slot\")"));

        string lab = Read("src/VoxelTycoonMP.Patches/Economy/Research/Lab_SetResearch_Patch.cs");
        Check("SOURCE: host-local lab research selection journals LabResearchIntent",
            lab.Contains("bool hostLocal = HostLocalJournal.Eligible;")
            && lab.Contains("if (hostLocal)")
            && lab.Contains("HostLocalJournal.Append(new NetMessage")
            && lab.Contains("MsgType.LabResearchIntent")
            && lab.Contains("ResearchId = value?.AssetId ?? 0"));

        string region = Read("src/VoxelTycoonMP.Patches/Economy/Regions/RegionManager_UnlockRegion_Patch.cs");
        Check("SOURCE: host-local region unlock journals RegionUnlockIntent",
            region.Contains("if (!HostLocalJournal.Eligible)")
            && region.Contains("HostLocalJournal.Append(new NetMessage")
            && region.Contains("MsgType.RegionUnlockIntent")
            && region.Contains("RegionId = region.Id"));

        // Реплей каждого типа идёт штатным обработчиком интента; тип в таблице ToHost/Both.
        string classification = Read("src/VoxelTycoonMP.Net/Protocol/MessageClassification.cs");
        string handlers = Read("src/VoxelTycoonMP/ModEntry/ModEntry.Handlers.Economy.cs");
        Check("SOURCE: replayable message types stay in the protocol classification",
            classification.Contains("[MsgType.ContractIntent]")
            && classification.Contains("[MsgType.LoanIntent]")
            && classification.Contains("[MsgType.CityFundIntent]")
            && classification.Contains("[MsgType.HqUpgradeIntent]")
            && classification.Contains("[MsgType.DepositSlotIntent]")
            && classification.Contains("[MsgType.LabResearchIntent]")
            && classification.Contains("[MsgType.RegionUnlockIntent]")
            && handlers.Contains("HandleCase_CityFundIntent")
            && handlers.Contains("HandleCase_HqUpgradeIntent")
            && handlers.Contains("HandleCase_LoanIntent")
            && handlers.Contains("HandleCase_EconomyIntent"));
    }
}
