using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Сообщения, пришедшие не в том порядке или дважды: имя раньше постройки, связь склада из сохранения,
// два ответа сверки вперемешку, один рельс в пакете два раза.
internal static class LateArrivalTests
{
    private static int _failed;

    public static int Run()
    {
        _failed = 0;
        Guard("names", NameBeforeBuilding);
        Guard("storage links", LinkDisabledInSave);
        Guard("zone answers", MixedZoneAnswers);
        Guard("rails", SameRailTwice);
        Console.WriteLine(_failed == 0 ? "LATE-ARRIVAL: ALL OK" : $"LATE-ARRIVAL: {_failed} FAILED");
        return _failed == 0 ? 0 : 1;
    }

    private static void Guard(string name, Action body)
    {
        try
        {
            body();
        }
        catch (Exception ex)
        {
            Check($"{name} crashed: {ex}", false);
        }
        finally
        {
            EconRegionLabTests.Cleanup();
        }
    }

    private static void Check(string name, bool ok)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name);
        if (!ok) _failed++;
    }

    private static void NameBeforeBuilding()
    {
        var lab = EconRegionLabTests.MakeLab(out var place);
        EconRegionLabTests.SetFakeNet(isHost: false, isActive: true);
        var world = (UniqueList<Building>)EconRegionLabTests.Field(typeof(BuildingManager), "_buildings").GetValue(LazyManager<BuildingManager>.Current);
        void Rename(string name) => RenameSync.ApplyConfirmed(new NetMessage { Type = MsgType.Renamed, RenameBuilding = place, RenameName = name });

        world.QuickRemove(lab);
        Rename("first");
        Rename("second");
        world.Add(lab);
        RenameSync.OnBuildingAppeared(lab);
        Check("name: a late building gets the newest name", lab.Name == "second");

        lab.Name = "own";
        RenameSync.OnBuildingAppeared(lab);
        Check("name: the waiting name is used once", lab.Name == "own");

        world.QuickRemove(lab);
        Rename("of the old one");
        RenameSync.ForgetRemoved(new[] { place });
        world.Add(lab);
        RenameSync.OnBuildingAppeared(lab);
        Check("name: another building on the same place does not inherit it", lab.Name == "own");

        world.QuickRemove(lab);
        Rename("of the last game");
        WorldData.EndSession();
        world.Add(lab);
        RenameSync.OnBuildingAppeared(lab);
        Check("name: nothing waits after the session", lab.Name == "own");

        Rename("direct");
        Check("name: a standing building is renamed at once", lab.Name == "direct");
    }

    // В сохранении связь 5-6 выключена. Хост включил её до первого снимка: гость получает пустой список.
    private static void LinkDisabledInSave()
    {
        var manager = (StorageNetworkManager)RuntimeHelpers.GetUninitializedObject(typeof(StorageNetworkManager));
        var nodes = new Dictionary<int, IStorageNetworkNode>();
        var enabled = new Dictionary<(int, int), bool>();
        EconRegionLabTests.SetInstanceField(EconRegionLabTests.Field(typeof(StorageNetworkManager), "_idToNode"), manager, nodes);
        EconRegionLabTests.SetInstanceField(EconRegionLabTests.Field(typeof(StorageNetworkManager), "_isEnabled"), manager, enabled);
        EconRegionLabTests.Inject(EconRegionLabTests.Field(typeof(LazyManager<StorageNetworkManager>), "_current"), manager);
        for (int id = 5; id <= 8; id++)
        {
            nodes[id] = new Node(id);
        }
        enabled[(5, 6)] = false;
        enabled[(7, 8)] = false;
        WorldStateSync.Reset();
        try
        {
            WorldStateSync.OnNodeRegistered();
            Check("link: nothing changes before the first list of the host", !manager.GetIsEnabled(nodes[5], nodes[6]));
            WorldStateSync.ApplyLinksPublic(new[] { 7, 8 });
            Check("link: a link switched off in the save is switched on after the host", manager.GetIsEnabled(nodes[5], nodes[6]));
            Check("link: the one the host keeps off stays off", !manager.GetIsEnabled(nodes[7], nodes[8]));
            WorldStateSync.ApplyLinksPublic(new[] { 5, 6 });
            Check("link: and back again", !manager.GetIsEnabled(nodes[5], nodes[6]) && manager.GetIsEnabled(nodes[7], nodes[8]));
        }
        finally
        {
            WorldStateSync.Reset();
        }
    }

    private static NetMessage Part(long seq, int[] zones, int index, int count, params string[] keys)
    {
        return new NetMessage
        {
            Type = MsgType.BuildingZones, ZoneMode = 1, WorldSeq = seq, ZoneKeys = zones, BuildingRefs = keys, ChunkIndex = index, ChunkCount = count
        };
    }

    private static void MixedZoneAnswers()
    {
        int[] here = { 1, 2 };
        var answer = new ZoneAnswer();
        Check("answer: a part is not the whole list", answer.Add(Part(10, here, 0, 2, "a0")) == null);
        Check("answer: two parts make the list", answer.Add(Part(10, here, 1, 2, "a1"))?.SetEquals(new[] { "a0", "a1" }) == true);

        foreach (var (what, other) in new[]
        {
            ("another moment", Part(11, here, 1, 2, "b1")),
            ("other zones", Part(10, new[] { 1, 3 }, 1, 2, "b1")),
            ("another length", Part(10, here, 1, 3, "b1"))
        })
        {
            answer.Add(Part(10, here, 0, 2, "a0"));
            Check($"answer: a part of {what} is not mixed in", answer.Add(other) == null);
            Check($"answer: after {what} the list is still whole", answer.Add(Part(10, here, 1, 2, "a1"))?.SetEquals(new[] { "a0", "a1" }) == true);
        }
        answer.Add(Part(10, here, 0, 3, "a0"));
        Check("answer: a lost part does not make a short list", answer.Add(Part(10, here, 2, 3, "a2")) == null);
        Check("answer: a repeated last part is not a list", new ZoneAnswer().Add(Part(10, here, 1, 2, "a1")) == null);
    }

    private static Rail MakeRail(RailElectrificationMode mode)
    {
        var rail = (Rail)RuntimeHelpers.GetUninitializedObject(typeof(Rail));
        EconRegionLabTests.SetCachedPtr(rail, new IntPtr(1));
        EconRegionLabTests.SetInstanceField(EconRegionLabTests.Field(typeof(Rail), "_electrificationMode"), rail, mode);
        return rail;
    }

    private static void SameRailTwice()
    {
        var modes = Enum.GetValues(typeof(RailElectrificationMode)).Cast<RailElectrificationMode>().ToArray();
        var (off, on) = (modes[0], modes[1]);
        var one = MakeRail(off);
        var two = MakeRail(off);
        var ready = MakeRail(on);
        Check("rails: the same rail twice is paid once", MiscIntents.TryPickRails(new Building[] { one, one }, on, out var picked) && picked.Count == 1);
        Check("rails: two rails are paid both", MiscIntents.TryPickRails(new Building[] { one, two }, on, out picked) && picked.Count == 2);
        Check("rails: a rail already in the mode is skipped", MiscIntents.TryPickRails(new Building[] { ready, one }, on, out picked) && picked.SequenceEqual(new[] { one }));
        Check("rails: a missing rail stops the whole package", !MiscIntents.TryPickRails(new Building[] { one, null }, on, out _));
    }

    internal sealed class Node : IStorageNetworkNode
    {
        public int NodeId { get; }

        public Node(int id) { NodeId = id; }

        public Building Building => null;

        public StorageNetworkLayer Layer => StorageNetworkLayer.None;

        public void GetAcceptedItems(List<Item> result) { }

        public void GetAvailableItems(List<CargoGroup> result) { }

        public void GetConnectedNodes(List<IStorageNetworkNode> targetNodes, List<IStorageNetworkNode> sourceNodes) { }

        public void GetStorages(List<IStorage> result) { }
    }
}
