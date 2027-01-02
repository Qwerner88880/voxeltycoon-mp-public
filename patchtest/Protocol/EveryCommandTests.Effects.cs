using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Deposits;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Удачная команда меняет мир один раз: повтор получает прежний ответ и ничего не делает.
// Если сбой случился уже после изменения, мир либо такой же, как до команды, либо хост загружает сохранение.
// Отказ гостю при оставшейся покупке — ошибка.
internal static partial class EveryCommandTests
{
    private const string Customer = "customer-guid";
    private const int Item = 31;

    private static CommandPipeline.State Steps => ((SessionData<CommandPipeline.State>)typeof(CommandPipeline)
        .GetField("Session", Any).GetValue(null)).Current;

    private static void Effects()
    {
        Once("loan", () =>
        {
            Set(_company, "<LoanStep>k__BackingField", 25000.0);
            Set(_company, "_maxLoanCount", 5);
            return (new NetMessage { Type = MsgType.LoanIntent, BuildPrice = 1, ResearchId = 2 }, () => $"{_company.LoanCount} loans");
        });
        Once("place at a deposit", () =>
        {
            var deposit = (Deposit)RuntimeHelpers.GetUninitializedObject(typeof(Deposit));
            deposit.Id = 5;
            EconRegionLabTests.SetInstanceField(EconRegionLabTests.Field(typeof(DepositManager), "_deposits"), Manager<DepositManager>.Current, new List<Deposit> { deposit });
            return (new NetMessage { Type = MsgType.DepositSlotIntent, DepositSlotDepositId = 5 }, () => $"{DepositClaims.PurchasesOf(5, Guid)} places");
        });
        Once("second licence", () =>
        {
            EconRegionLabTests.InstallRegionManager(EconRegionLabTests.MakeRegion(905, RegionState.Unlocked, areaCount: 100, tier: 0));
            return (new NetMessage { Type = MsgType.RegionUnlockIntent, RegionId = 905 }, () => $"licence {CompanyRegions.HasLicense(Guid, 905)}");
        });
        Once("contract signed", () =>
        {
            ContractRegistry.OnDelivery(Guid, Customer, Item, 2.0, 1f);
            return (new NetMessage { Type = MsgType.ContractIntent, ContractAction = ContractSync.ActionSign, ContractItemId = Item, ContractCustomerGuid = Customer }, ContractState);
        });
        Once("contract renewed", () =>
        {
            Sign();
            ContractRegistry.ActiveFor(Customer, Item).Satisfaction = 70f;
            ContractRegistry.NowProvider = () => 60.0;
            return (new NetMessage { Type = MsgType.ContractIntent, ContractAction = ContractSync.ActionRenew, ContractId = ContractRegistry.ActiveFor(Customer, Item).Id }, ContractState);
        });
        Once("contract ended", () =>
        {
            Sign();
            return (new NetMessage { Type = MsgType.ContractIntent, ContractAction = ContractSync.ActionTerminate, ContractId = ContractRegistry.ActiveFor(Customer, Item).Id }, ContractState);
        });
        Once("name of a building", () =>
        {
            var lab = EconRegionLabTests.MakeLab(out var place);
            Set(lab, "_company", _company, typeof(Building));
            return (new NetMessage { Type = MsgType.RenameIntent, RenameBuilding = place, RenameName = "New name" }, () => "name " + lab.Name);
        }, coop: true);
        Once("laboratory switched on", () =>
        {
            var lab = EconRegionLabTests.MakeLab(out var place);
            var message = new NetMessage { Type = MsgType.MineEnabledIntent, AssetId = place.AssetId, X = place.X, Y = place.Y, Z = place.Z, Rotation = place.Rotation, VehicleEnabled = true };
            return (message, () => $"on {lab.IsEnabled}");
        }, coop: true);
        Once("link of two storages", () =>
        {
            var network = LazyManager<StorageNetworkManager>.Current;
            var nodes = new Dictionary<int, IStorageNetworkNode> { [5] = new LateArrivalTests.Node(5), [6] = new LateArrivalTests.Node(6) };
            Set(network, "_idToNode", nodes);
            return (new NetMessage { Type = MsgType.StorageLinkIntent, SourceNodeId = 5, TargetNodeId = 6, LinkEnabled = false }, () => $"linked {network.GetIsEnabled(nodes[5], nodes[6])}");
        }, coop: true);
        Once("rule of replacement", () =>
        {
            ReplacementPolicy.Reset();
            return (new NetMessage { Type = MsgType.ReplacementSettingsIntent, CompanyGuid = Guid, ReplacementMoneyThreshold = 2f, ReplacementWearThreshold = float.MinValue }, ReplacementPolicy.SnapshotJson);
        });
        LostPenalty();
    }

    // Контракт закрыт, а неустойка не списалась: раньше это оставалось строкой в логе, а гость получал «выполнено»
    private static void LostPenalty()
    {
        World();
        Sign();
        EconRegionLabTests.SetEvent(_company, "BudgetChanged", (Action<double, BudgetItem>)((_, _) => throw new InvalidOperationException("fault injection: budget")));
        var answer = Send(new NetMessage { Type = MsgType.ContractIntent, ContractAction = ContractSync.ActionTerminate, ContractId = ContractRegistry.ActiveFor(Customer, Item).Id });
        EconRegionLabTests.SetEvent(_company, "BudgetChanged", null);
        Check("ContractIntent: a penalty that failed halfway loads the last save", answer.Result == ApplyResult.Failed && MpTaint.Active);
    }

    private static void Set(object target, string field, object value, Type type = null)
    {
        EconRegionLabTests.SetInstanceField(EconRegionLabTests.Field(type ?? target.GetType(), field), target, value);
    }

    private static void Sign()
    {
        ContractRegistry.OnDelivery(Guid, Customer, Item, 2.0, 1f);
        if (!ContractRegistry.TrySign(Guid, Customer, Item, out string reason)) throw new InvalidOperationException(reason);
    }

    private static string ContractState()
    {
        var contract = ContractRegistry.ActiveFor(Customer, Item);
        return contract == null ? "no contract" : $"contract until {contract.ExpiresAt}";
    }

    private static string Everything(Func<string> state) => $"{state()}, money {_company.Money:0}";

    private static void Once(string what, Func<(NetMessage Message, Func<string> State)> prepare, bool coop = false)
    {
        World(coop);
        var (message, state) = prepare();
        string before = Everything(state);
        var copy = MpJson.Deserialize<NetMessage>(MpJson.Serialize(message));
        var first = Send(message);
        if (first.Code != 0) Console.WriteLine("        " + first);
        string after = Everything(state);
        Check($"{message.Type}: {what} is applied ({before} -> {after})", first.Code == NetSession.OpResultCodes.Ok && after != before && OperationStreams.WorldSeq == 1);
        var again = Send(copy);
        Check($"{message.Type}: {what}, the repeat changes nothing and gets the same answer",
            !again.Ran && again.Code == first.Code && Everything(state) == after && OperationStreams.WorldSeq == 1);

        World(coop);
        (message, state) = prepare();
        before = Everything(state);
        Steps.BeforeFinishStep = step =>
        {
            if (step == "complete") throw new InvalidOperationException("fault injection: complete");
        };
        Answer broken;
        try
        {
            broken = Send(message);
        }
        finally
        {
            Steps.BeforeFinishStep = null;
        }
        after = Everything(state);
        Check($"{message.Type}: {what}, a late fault leaves no half of it ({before} -> {after}, last save {(MpTaint.Active ? "is loaded" : "is not needed")})",
            broken.Code != NetSession.OpResultCodes.Ok && (MpTaint.Active || broken.Code == NetSession.OpResultCodes.Rejected && after == before));
    }
}
