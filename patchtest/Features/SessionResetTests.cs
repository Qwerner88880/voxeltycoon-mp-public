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
internal static class SessionResetTests
{
    private static int _failed;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- SessionReset / FlattenUndoStore --");
        try
        {
            CheckFlattenUndoStoreIsBcl();
            CheckSharedStateTypePolicy();
            CheckResetStepIsolation();
            CheckActualResetClearsRepresentativeState();
            CheckWorldIdentitySplit();
            CheckNewWorldForgetsPreviousOne();
            CheckRejoiningGuestKeepsCompany();
            CheckNextHostGetsCleanClientState();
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

    private static void CheckSharedStateTypePolicy()
    {
        string root = FindRoot();
        var allowedGets = new HashSet<string>(StringComparer.Ordinal)
        {
            "Action", "Action<byte[], int>", "Dictionary<long, int[]>", "Transform",
            "bool", "double", "float", "int", "long", "string"
        };
        var allowedNewRoots = new HashSet<string>(StringComparer.Ordinal)
        {
            "Action", "Func", "ValueTuple"
        };
        var unknownGets = new List<string>();
        var unknownNews = new List<string>();
        int files = 0;
        foreach (string file in Directory.GetFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            files++;
            string source = File.ReadAllText(file);
            foreach (Match match in Regex.Matches(source, @"SharedState\.(?:Get|GetOrCreate)<"))
            {
                int i = match.Index + match.Length;
                int depth = 1;
                int j = i;
                while (j < source.Length && depth > 0)
                {
                    if (source[j] == '<') depth++;
                    else if (source[j] == '>') depth--;
                    j++;
                }
                string type = Regex.Replace(source.Substring(i, Math.Max(0, j - i - 1)), @"\s+", " ").Trim();
                if (!allowedGets.Contains(type))
                {
                    unknownGets.Add(file.Substring(root.Length).TrimStart('\\', '/') + ": " + type);
                }
            }
            foreach (Match match in Regex.Matches(source, @"SharedState\.Set\("))
            {
                int i = match.Index + match.Length;
                int depth = 1;
                int j = i;
                bool inString = false;
                bool escaped = false;
                while (j < source.Length && depth > 0)
                {
                    char c = source[j];
                    if (inString)
                    {
                        if (escaped) escaped = false;
                        else if (c == '\\') escaped = true;
                        else if (c == '"') inString = false;
                    }
                    else if (c == '"') inString = true;
                    else if (c == '(') depth++;
                    else if (c == ')') depth--;
                    j++;
                }
                string args = source.Substring(i, Math.Max(0, j - i - 1));
                foreach (Match made in Regex.Matches(args, @"\bnew\s+([A-Za-z_][\w\.]*)"))
                {
                    string type = made.Groups[1].Value;
                    int dot = type.LastIndexOf('.');
                    string simple = dot >= 0 ? type.Substring(dot + 1) : type;
                    if (!allowedNewRoots.Contains(simple))
                    {
                        unknownNews.Add(file.Substring(root.Length).TrimStart('\\', '/') + ": " + type);
                    }
                }
            }
        }
        Check("SHARED: source files scanned", files > 0);
        Check("SHARED: all Get/GetOrCreate types are BCL or shared engine handles",
            unknownGets.Count == 0);
        foreach (string unknown in unknownGets)
        {
            Console.WriteLine("    unexpected SharedState type: " + unknown);
        }
        Check("SHARED: inline Set(new ...) types are BCL", unknownNews.Count == 0);
        foreach (string unknown in unknownNews)
        {
            Console.WriteLine("    unexpected SharedState.Set type: " + unknown);
        }
    }

    private static string FindRoot()
    {
        string folder = AppContext.BaseDirectory;
        while (folder != null)
        {
            if (File.Exists(Path.Combine(folder, "tools", "verify_all.cmd")))
            {
                return folder;
            }
            folder = Directory.GetParent(folder)?.FullName;
        }
        throw new InvalidOperationException("repo root not found");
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
        FieldInfo joinField = typeof(ModEntry).GetField("_joinGateBuffer",
            BindingFlags.NonPublic | BindingFlags.Static);
        var joinBuffer = (IDictionary)joinField?.GetValue(null);
        MethodInfo reset = typeof(ModEntry).GetMethod("ResetStaticSessionState",
            BindingFlags.NonPublic | BindingFlags.Static);
        Check("RESET: reset hooks found", joinField != null && joinBuffer != null && reset != null);
        if (joinField == null || joinBuffer == null || reset == null)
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
        Check("RESET: join-gate buffer cleared", joinBuffer.Count == 0);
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

    private static void CheckSessionInventoryDoc()
    {
        string root = FindRoot();
        string[] baseline = File.ReadAllLines(Path.Combine(root, "tools", "static_state_baseline.txt"));
        string doc = File.ReadAllText(Path.Combine(root, "docs", "SESSION_STATE_ISOLATION.md"));
        int missing = 0;
        int names = 0;
        foreach (string raw in baseline)
        {
            string name = raw.Trim();
            if (name.Length == 0) continue;
            names++;
            int dot = name.LastIndexOf('.');
            string type = dot > 0 ? name.Substring(0, dot) : name;
            string field = dot > 0 ? name.Substring(dot + 1) : name;
            if (!doc.Contains("`" + type + "`") || !doc.Contains("`" + field + "`"))
            {
                missing++;
            }
        }
        Check("T-13: session inventory has " + names + " baseline names", names > 0);
        Check("T-13: session inventory doc covers all baseline static fields", missing == 0);
        Check("T-13: inventory doc states actual baseline count", doc.Contains(names + " имён"));
    }

    // Мир из сейва без данных мода: Read не вызывается, поэтому забыть прошлый мир обязан сам старт
    private static void CheckNewWorldForgetsPreviousOne()
    {
        FieldInfo slot = typeof(MpWorldSave).GetField("_slotFilename", BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo start = typeof(ModEntry).GetMethod("ResetStateForNewWorld", BindingFlags.NonPublic | BindingFlags.Instance);
        Check("WORLD: slot field and world start found", slot != null && start != null);
        if (slot == null || start == null) return;
        slot.SetValue(null, "previous-world.sav");
        AuthorshipRegistry.RecordVehicle(990001, "previous-author");
        try
        {
            start.Invoke(System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ModEntry)), null);
        }
        catch (TargetInvocationException)
        {
            // дальше по шагам нужны объекты игры — здесь проверяются первые два
        }
        Check("WORLD: a new world does not inherit the save slot", MpWorldSave.CurrentSlotFilename == null);
        Check("WORLD: a new world does not inherit authorship",
            AuthorshipRegistry.Count == 0 && AuthorshipRegistry.TakeDirtyDelta().Count == 0);
        MpWorldSave.Reset();
        AuthorshipRegistry.Reset();
    }

    // Переподключение из мира: назначение пришло ещё в старый мир, хост второй раз его не пришлёт
    private static void CheckRejoiningGuestKeepsCompany()
    {
        MethodInfo close = typeof(ModEntry).GetMethod("ClearRegistries", BindingFlags.NonPublic | BindingFlags.Static);
        Check("WORLD: world close hook found", close != null);
        if (close == null) return;
        try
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
            // старый мир уже открыт: назначение применено, ждать нечего
            CompanyClient.OnWorldReady();
            close.Invoke(null, new object[] { false });
            Check("WORLD: the closing world still drops its company list", CompanyRegistry.Companies.Count == 0);
            CompanyClient.OnWorldReady();
            Check("WORLD: rejoining from inside a world keeps the assigned company",
                CompanyClient.MyCompanyGuid == "guest-co" && CompanyClient.MyIdentityGuid == "guest-id"
                && CompanyRegistry.IsSeparate && CompanyRegistry.ByGuid("guest-co") != null);
        }
        finally
        {
            CompanyClient.Reset();
            CompanyRegistry.Clear();
        }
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
