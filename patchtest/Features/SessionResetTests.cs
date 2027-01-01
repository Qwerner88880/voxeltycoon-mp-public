using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace PatchTest;

// D-5: FlattenUndoStore в AppDomain-слоте обязан быть BCL-словарём, а не
// классом мода. D-15: ResetStaticSessionState не должен обрывать остальные
// сбросы исключением одного шага; сам сброс проверяется на представителях.
internal static partial class SessionResetTests
{

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- SessionReset / FlattenUndoStore --");
        try
        {
            CheckFlattenUndoStoreIsBcl();
            CheckSharedStateTypePolicy();
            CheckResetStepIsolation();
            CheckOneBrokenHolderDoesNotStopOthers();
            CheckActualResetClearsRepresentativeState();
            CheckWorldIdentitySplit();
            CheckHostPieces();
            CheckNewWorldForgetsPreviousOne();
            CheckNewWorldReplacesAllWorldData();
            CheckGuestKeepsHostCompanies();
            CheckNextHostGetsCleanClientState();
            CheckSessionEndForgetsOperationData();
            CheckLoaderForwardsLifecycle();
            CheckSessionInventoryDoc();
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  session reset suite crashed: " + ex);
            return 1;
        }
    }

    private static void CheckFlattenUndoStoreIsBcl()
    {
        TrackBuildSync.ResetSessionState();
        try
        {
            TrackBuildSync.FlattenUndoStore.Add(101, new[] { 1, 2, 3 });
            object raw = SharedState.Raw("VTMP.TrackFlattenUndo");
            Check("RESET: flatten undo slot is a BCL Dictionary", raw is Dictionary<long, int[]>);
            Check("RESET: flatten undo slot is not a mod type",
                raw != null && raw.GetType().Assembly == typeof(Dictionary<long, int[]>).Assembly);
            int[] first = TrackBuildSync.FlattenUndoStore.Take(101);
            Check("RESET: flatten undo round-trips",
                first != null && first.Length == 3 && first[0] == 1 && first[2] == 3);
            Check("RESET: flatten undo Take removes record",
                TrackBuildSync.FlattenUndoStore.Take(101) == null);

            for (long id = 201; id <= 217; id++)
            {
                TrackBuildSync.FlattenUndoStore.Add(id, new[] { (int)id, 0, 0 });
            }
            Check("RESET: flatten undo keeps capacity 16 and evicts oldest",
                TrackBuildSync.FlattenUndoStore.Take(201) == null
                && TrackBuildSync.FlattenUndoStore.Take(217) != null);
            TrackBuildSync.FlattenUndoStore.Add(301, new[] { 1, 2, 3 });
            TrackBuildSync.Reset();
            Check("RESET: TrackBuildSync.Reset preserves pending flatten undo",
                TrackBuildSync.FlattenUndoStore.Take(301) != null);
            TrackBuildSync.FlattenUndoStore.Add(302, new[] { 1, 2, 3 });
            TrackBuildSync.ResetSessionState();
            Check("RESET: TrackBuildSync.ResetSessionState clears flatten undo store",
                TrackBuildSync.FlattenUndoStore.Take(302) == null);
        }
        finally
        {
            TrackBuildSync.ResetSessionState();
        }
    }

    private sealed class BrokenState
    {
        public static bool Fail;

        public BrokenState()
        {
            if (Fail) throw new InvalidOperationException("fault injection: reset");
        }
    }

    private sealed class NextState
    {
        public int Value;
    }

    // Данные одного типа не сбросились: остальные обязаны забыть прошлую игру, а сбой — дойти до вызвавшего.
    private static void CheckOneBrokenHolderDoesNotStopOthers()
    {
        var broken = new SessionData<BrokenState>();
        var next = new SessionData<NextState>();
        next.Current.Value = 7;
        bool reported = false;
        BrokenState.Fail = true;
        try
        {
            WorldData.EndSession();
        }
        catch (Exception ex)
        {
            reported = true;
            Console.WriteLine("  reset failure: " + ex.Message);
        }
        finally
        {
            BrokenState.Fail = false;
        }
        Check("RESET: one broken holder does not keep the others", next.Current.Value == 0);
        Check("RESET: the broken holder is reported", reported);
        WorldData.EndSession();
        Check("RESET: the next reset works again", broken.Current != null);
    }

    private static void CheckResetStepIsolation()
    {
        bool escaped = false;
        int nextRan = 0;
        try
        {
            ModEntry.RunResetStep("test-throw", () => throw new InvalidOperationException("probe"));
            ModEntry.RunResetStep("test-next", () => nextRan++);
        }
        catch (Exception)
        {
            escaped = true;
        }
        Check("RESET: one failed step does not escape", !escaped);
        Check("RESET: next step still runs after failed step", nextRan == 1);
    }

    private static void CheckActualResetClearsRepresentativeState()
    {
        var joinBuffer = (IDictionary)JoinGateBuffer.Buffers;
        MethodInfo reset = typeof(ModEntry).GetMethod("ResetStaticSessionState",
            BindingFlags.NonPublic | BindingFlags.Static);
        Check("RESET: reset hooks found", joinBuffer != null && reset != null);
        if (joinBuffer == null || reset == null)
        {
            return;
        }
        joinBuffer[88002] = new List<string> { "stale" };
        Permissions.Buildings = false;
        TrackBuildSync.BuildingTracks = true;
        TrackBuildSync.FlattenUndoStore.Add(777, new[] { 4, 5, 6 });
        OperationStreams.OnWorldStarted();
        OperationStreams.RegisterPeer(88003, "isolation-stale-nonce", 123UL, "isolation-stale-guid");
        HostPeerRegistry.Open(88004, "IsolationStale", "isolation-stale-host-nonce");
        PlayerRegistry.HostAddPeer(88005, 88005, "IsolationStale", null, "isolation-stale-guid");
        SharedState.Set("VTMP.SessionId", "isolation-stale-session");
        SharedState.Set("VTMP.MyPlayerId", 88005);
        SharedState.Set("VTMP.ClientJoinNonce", "isolation-stale-client-nonce");
        SharedState.Set("VTMP.ClientOpSeq", 77L);

        bool escaped = false;
        try
        {
            reset.Invoke(null, new object[] { false });
        }
        catch (Exception)
        {
            escaped = true;
        }
        Check("RESET: ResetStaticSessionState completes", !escaped);
        Check("RESET: join-gate buffer cleared", JoinGateBuffer.Buffers.Count == 0);
        Check("RESET: Permissions reset to defaults", Permissions.Buildings);
        Check("RESET: TrackBuildSync state reset", !TrackBuildSync.BuildingTracks);
        Check("RESET: flatten undo cleared", TrackBuildSync.FlattenUndoStore.Take(777) == null);
        Check("RESET: OperationStreams/PlayerIds cleared",
            OperationStreams.PlayerIdOf(88003) == 0);
        Check("RESET: PlayerRegistry cleared", PlayerRegistry.Find(88005) == null);
        Check("RESET: HostPeerRegistry cleared", HostPeerRegistry.Find(88004) == null);
        Check("RESET: SharedState identity slots cleared",
            SharedState.Raw("VTMP.SessionId") == null
            && SharedState.Raw("VTMP.MyPlayerId") == null
            && SharedState.Raw("VTMP.ClientJoinNonce") == null
            && SharedState.Get<long>("VTMP.ClientOpSeq") == 0);
    }

    // Мир из сейва без данных мода: Read не вызывается, поэтому забыть прошлый мир обязан сам старт
    private static void CheckNewWorldForgetsPreviousOne()
    {
        object world = typeof(MpWorldSave).GetField("World", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
        object state = world?.GetType().GetProperty("Current")?.GetValue(world);
        FieldInfo slot = state?.GetType().GetField("SlotFilename");
        MethodInfo start = typeof(ModEntry).GetMethod("ResetStateForNewWorld", BindingFlags.NonPublic | BindingFlags.Instance);
        Check("WORLD: slot field and world start found", slot != null && start != null);
        if (slot == null || start == null) return;
        slot.SetValue(state, "previous-world.sav");
        AuthorshipRegistry.RecordVehicle(990001, "previous-author");
        StartWorld(start);
        Check("WORLD: a new world does not inherit the save slot", MpWorldSave.CurrentSlotFilename == null);
        Check("WORLD: a new world does not inherit authorship",
            AuthorshipRegistry.Count == 0 && AuthorshipRegistry.TakeDirtyDelta().Count == 0);
        MpWorldSave.Reset();
        AuthorshipRegistry.Reset();
    }

    private static void StartWorld(MethodInfo start)
    {
        try
        {
            start.Invoke(System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ModEntry)), null);
        }
        catch (TargetInvocationException)
        {
            // дальше по шагам нужны объекты игры — здесь проверяется начало, где забывается прошлый мир
        }
    }

    // Каждый WorldData мода, включая добавленные позже: старт мира обязан дать ему чистый объект
    private static void CheckNewWorldReplacesAllWorldData()
    {
        MethodInfo start = typeof(ModEntry).GetMethod("ResetStateForNewWorld", BindingFlags.NonPublic | BindingFlags.Instance);
        var before = new Dictionary<string, KeyValuePair<object, object>>();
        foreach (Type type in typeof(ModEntry).Assembly.GetTypes())
        {
            if (type.ContainsGenericParameters) continue;
            foreach (FieldInfo field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (!typeof(WorldData).IsAssignableFrom(field.FieldType)) continue;
                Check("WORLD: " + type.Name + "." + field.Name + " is readonly", field.IsInitOnly);
                object holder = field.GetValue(null);
                before[type.Name + "." + field.Name] = new KeyValuePair<object, object>(holder, CurrentOf(holder));
            }
        }
        var party = new HashSet<string>();
        var session = new HashSet<string>();
        var linked = new HashSet<string>();
        foreach (var pair in before)
        {
            Type kind = pair.Value.Key.GetType().GetGenericTypeDefinition();
            if (kind == typeof(PartyData<>)) party.Add(pair.Key);
            if (kind == typeof(SessionData<>)) session.Add(pair.Key);
            if (kind == typeof(WorldSessionData<>)) linked.Add(pair.Key);
        }
        Check("WORLD: world data found (" + (before.Count - party.Count - session.Count) + ")", before.Count - party.Count - session.Count >= 7);
        Check("WORLD: party data found (" + party.Count + ")", party.Count >= 8);
        StartWorld(start);
        foreach (var pair in before)
        {
            bool replaced = !ReferenceEquals(pair.Value.Value, CurrentOf(pair.Value.Key));
            if (party.Contains(pair.Key))
            {
                Check("WORLD: " + pair.Key + " got from the host survives the start of the world", !replaced);
            }
            else if (session.Contains(pair.Key))
            {
                Check("WORLD: " + pair.Key + " of the network session survives the start of the world", !replaced);
            }
            else
            {
                Check("WORLD: " + pair.Key + " starts clean in a new world", replaced);
            }
        }
        CloseWorld(false);
        foreach (string name in party)
        {
            Check("WORLD: " + name + " is forgotten when the world closes",
                !ReferenceEquals(before[name].Value, CurrentOf(before[name].Key)));
        }
        typeof(ModEntry).GetMethod("ResetStaticSessionState", BindingFlags.NonPublic | BindingFlags.Static)
            .Invoke(null, new object[] { false });
        foreach (string name in session)
        {
            Check("WORLD: " + name + " is forgotten when the network session ends",
                !ReferenceEquals(before[name].Value, CurrentOf(before[name].Key)));
        }
        CheckSessionDataOutlivesWorld();
        CheckWorldSessionData();
        Check("WORLD: world data of the session found (" + linked.Count + ")", linked.Count >= 4);
    }

    private static readonly WorldSessionData<List<int>> LinkedProbe = new();

    // Сверка мира живёт, пока живы и мир, и сеть: закрытие партии её не трогает
    private static void CheckWorldSessionData()
    {
        LinkedProbe.Current.Add(1);
        WorldData.CloseParty();
        Check("WORLD+SESSION: a closed party keeps it", LinkedProbe.Current.Count == 1);
        WorldData.StartNewWorld();
        Check("WORLD+SESSION: a new world forgets it", LinkedProbe.Current.Count == 0);
        LinkedProbe.Current.Add(1);
        WorldData.EndSession();
        Check("WORLD+SESSION: the end of the network game forgets it", LinkedProbe.Current.Count == 0);
    }

    // Вид данных решает, когда они забываются: перепутать виды — потерять очередь гостя при загрузке мира
    private static readonly SessionData<List<int>> Probe = new();

    private static void CheckSessionDataOutlivesWorld()
    {
        Probe.Current.Add(1);
        WorldData.StartNewWorld();
        WorldData.CloseParty();
        Check("SESSION: a new world and a closed party keep the network data", Probe.Current.Count == 1);
        WorldData.EndSession();
        Check("SESSION: the end of the network game forgets it", Probe.Current.Count == 0);
    }

    private static void CloseWorld(bool endSession)
    {
        MethodInfo close = typeof(ModEntry).GetMethod("ClearRegistries", BindingFlags.NonPublic | BindingFlags.Static);
        close.Invoke(null, new object[] { endSession });
    }

    // Гость получает компании от хоста в меню, а мир грузит потом
    private static void CheckGuestKeepsHostCompanies()
    {
        MethodInfo start = typeof(ModEntry).GetMethod("ResetStateForNewWorld", BindingFlags.NonPublic | BindingFlags.Instance);
        AssignGuestCompany();
        StartWorld(start);
        Check("WORLD: first join keeps the assigned company",
            CompanyClient.MyCompanyGuid == "guest-co" && CompanyRegistry.IsSeparate && CompanyRegistry.ByGuid("guest-co") != null);
        // переподключение из мира: назначение пришло ещё в старый мир, хост второй раз его не пришлёт
        CompanyClient.OnWorldReady();
        AssignGuestCompany();
        CloseWorld(false);
        StartWorld(start);
        CompanyClient.OnWorldReady();
        Check("WORLD: rejoining from inside a world keeps the assigned company",
            CompanyClient.MyCompanyGuid == "guest-co" && CompanyClient.MyIdentityGuid == "guest-id"
            && CompanyRegistry.IsSeparate && CompanyRegistry.ByGuid("guest-co") != null);
        CompanyClient.Reset();
        CompanyRegistry.Clear();
    }

    private static void AssignGuestCompany()
    {
        CompanyClient.ApplyAssignment(new NetMessage
        {
            Type = MsgType.CompanyAssignment,
            PlayerIdentityGuid = "guest-id",
            AssignedCompanyGuid = "guest-co",
            CompaniesJson = MpJson.Serialize(new CompanyRegistry.Snapshot
            {
                Mode = "separate",
                Companies = new List<CompanyRecord>
                {
                    new() { Guid = "host-co", CompanyId = 1, Name = "Host", IsMain = true },
                    new() { Guid = "guest-co", CompanyId = 2, Name = "Guest" }
                },
                Bindings = new List<PlayerBinding>()
            })
        });
    }

    private static object CurrentOf(object holder)
    {
        return holder.GetType().GetProperty("Current").GetValue(holder);
    }

    private static void CheckNextHostGetsCleanClientState()
    {
        MultiplayerState.ClientWorldInstanceId = "previous-host-world";
        MultiplayerState.ClientWorldSeq = 4321;
        MethodInfo reset = typeof(ModEntry).GetMethod("ResetStaticSessionState", BindingFlags.NonPublic | BindingFlags.Static);
        reset.Invoke(null, new object[] { false });
        Check("RESET: commands to the next host carry no previous world id", MultiplayerState.ClientWorldInstanceId == null);
        Check("RESET: world counter of the previous host cleared", MultiplayerState.ClientWorldSeq == 0);
    }

    // Данные, у которых больше нет отдельного шага сброса: следующая сетевая игра их не видит
    private static void CheckSessionEndForgetsOperationData()
    {
        ModEntry.NoteWorldTouched("session-probe", 42);
        Chronicle.Apply(MpJson.Serialize(new Chronicle.Event { EventId = 990001, SessionId = "probe" }));
        int revision = Chronicle.Revision;
        MutationJournal.Open();
        bool before = ModEntry.LastTouchedByWorldSeq.Count > 0 && Chronicle.LastEventId == 990001 && MutationJournal.Usable;
        MethodInfo reset = typeof(ModEntry).GetMethod("ResetStaticSessionState", BindingFlags.NonPublic | BindingFlags.Static);
        reset.Invoke(null, new object[] { false });
        Check("RESET: touch marks, chronicle and mutation journal forgotten",
            before && ModEntry.LastTouchedByWorldSeq.Count == 0 && Chronicle.LastEventId == 0 && !MutationJournal.Usable);
        // окно хроники перестраивается по смене ревизии: молча опустевшая лента осталась бы на экране
        Check("RESET: emptied chronicle changes its revision", Chronicle.Revision != revision);
    }

    private static void CheckWorldIdentitySplit()
    {
        MethodInfo reset = typeof(ModEntry).GetMethod("ResetStaticSessionState",
            BindingFlags.NonPublic | BindingFlags.Static);
        Check("RESET: parameterized reset hook found", reset != null);
        if (reset == null) return;
        string hosting = File.ReadAllText(Path.Combine(FindRoot(), "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Hosting.cs"));
        Check("RESET: EndHosting passes preserveWorldIdentity only for worldSwitch:false",
            hosting.Contains("ResetStaticSessionState(preserveWorldIdentity: !worldSwitch)"));
        OperationStreams.OnWorldStarted();
        OperationStreams.SeedWorldSeq(500);
        OperationStreams.RegisterPeer(88010, "identity-split-nonce-a", 1UL, "identity-split-guid");
        int firstPlayerId = OperationStreams.PlayerIdOf(88010);
        string hash = OperationStreams.HashOf("{}");
        long seqBefore = 0;
        if (OperationStreams.Begin(88010, "identity-split-nonce-a", 1, hash, out _) == OperationStreams.Verdict.Proceed)
        {
            OperationStreams.Complete(88010, "identity-split-nonce-a", 1, true, out seqBefore);
        }
        long worldBefore = OperationStreams.WorldSeq;
        reset.Invoke(null, new object[] { true });
        Check("RESET: same-world stop clears peer streams", OperationStreams.PlayerIdOf(88010) == 0);
        Check("RESET: same-world stop preserves WorldSeq", worldBefore > 0 && OperationStreams.WorldSeq == worldBefore);
        OperationStreams.RegisterPeer(88011, "identity-split-nonce-b", 1UL, "identity-split-guid");
        Check("RESET: same-world stop preserves monotonic PlayerId",
            firstPlayerId > 0 && OperationStreams.PlayerIdOf(88011) == firstPlayerId + 1);
        reset.Invoke(null, new object[] { false });
        Check("RESET: new-world/full reset clears streams and WorldSeq",
            OperationStreams.PlayerIdOf(88011) == 0 && OperationStreams.WorldSeq == 0);
        OperationStreams.RegisterPeer(88012, "identity-split-nonce-c", 1UL, "identity-split-guid");
        Check("RESET: new-world/full reset restarts PlayerId at 1", OperationStreams.PlayerIdOf(88012) == 1);
        OperationStreams.OnWorldStarted();
    }
}
