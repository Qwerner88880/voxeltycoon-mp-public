using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace PatchTest;

// VT205-02: host-Hello до завершения Steam-auth и допуска (whitelist/capacity) не должен
// создавать поток операций/PlayerId/запись ростера и снимать чужой Recovering-слот;
// повторные Hello троттлятся до регистрации. Тесты идут через настоящий
// ModEntry.HandleCase_Hello → SaveSync.HandleHello → OnClientJoined → AdmitHostPeer
// с детерминированным вердиктом SteamAuth.BeginOverride (Steam-рантайма нет).
internal static class HelloAdmissionTests
{
    private static int _failed;
    private static float _now;

    private static readonly BindingFlags StaticPrivate = BindingFlags.Static | BindingFlags.NonPublic;

    private static readonly FieldInfo SaveSyncField =
        typeof(ModEntry).GetField("_saveSync", StaticPrivate);

    private static readonly MethodInfo HandleHelloMethod =
        typeof(ModEntry).GetMethod("HandleCase_Hello", BindingFlags.Instance | BindingFlags.NonPublic);

    private static string _ownHash;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    private static string NewGuid() => Guid.NewGuid().ToString("N");

    private static NetMessage MakeHello(string guid, string nonce, string name)
    {
        _ownHash ??= VoxelTycoonMP.AntiTamper.OwnHashHexForHello();
        return new NetMessage
        {
            Type = MsgType.Hello,
            ProtocolVersion = MpLog.Version,
            BuildId = MpLog.BuildId,
            PlayerIdentityGuid = guid,
            JoinNonce = nonce,
            JoinAttemptId = NewGuid(),
            PlayerName = name,
            AssemblyHash = _ownHash
        };
    }

    private static void ResetHostWorld()
    {
        HostRequestThrottle.Reset();
        OperationStreams.OnWorldStarted();
        PlayerRegistry.Clear();
        HostPeerRegistry.Clear();
        SteamIdentityRegistry.Clear();
        while (MultiplayerState.MainThreadActions.TryDequeue(out _))
        {
        }
    }

    private static int SeedRecovering(int peerKey, string guid, string nonce, string tag)
    {
        OperationStreams.RegisterPeer(peerKey, nonce, 0, guid);
        int playerId = OperationStreams.PlayerIdOf(peerKey);
        PlayerRegistry.HostAddPeer(peerKey, playerId, "Victim", null, guid);
        PlayerRegistry.HostSetState(peerKey, PlayerRegistry.PlayerState.Recovering);
        HostPeerRegistry.Open(peerKey, "Victim", nonce);
        HostPeerRegistry.SetPhase(peerKey, HostPeerPhase.Ready);
        HostPeerRegistry.KeepForRecovery(peerKey, 120000, "g:" + guid);
        return playerId;
    }

    private static bool Contains(string text, string value) => text.IndexOf(value, StringComparison.Ordinal) >= 0;

    private static string FindRoot()
    {
        string folder = AppContext.BaseDirectory;
        while (folder != null)
        {
            if (File.Exists(Path.Combine(folder, "tools", "verify_all.cmd"))) return folder;
            folder = Directory.GetParent(folder)?.FullName;
        }
        throw new InvalidOperationException("repo root not found");
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- Hello admission (VT205-02) --");
        Func<float> savedClock = HostRequestThrottle.Clock;
        NetSession savedNet = ModEntry.Net;
        object savedSaveSync = SaveSyncField?.GetValue(null);
        object savedSyncInstance = typeof(SaveSync).GetField("_instance", StaticPrivate)?.GetValue(null);
        SessionRole savedRole = SessionController.Role;
        SessionState savedState = SessionController.State;
        bool savedHostFlag = SharedState.Get<bool>("VTMP.IsHost");
        bool savedActiveFlag = SharedState.Get<bool>("VTMP.IsActive");
        int savedJoiningPeer = MultiplayerState.JoiningPeerKey;
        bool savedJoinReplay = MultiplayerState.JoinReplay;
        bool savedWhitelistEnabled = MpMeta.CurrentWhitelist.Enabled;
        Func<int, NetMessage, bool, SteamAuth.Verdict> savedBeginOverride = SteamAuth.BeginOverride;
        var cleanupPeers = new[] { 77, 78, 88, 89, 90, 91, 92, 93, 999 };
        try
        {
            if (SaveSyncField == null || HandleHelloMethod == null)
            {
                Check("reflection: ModEntry._saveSync / HandleCase_Hello found", false);
                return 1;
            }

            _now = 1000f;
            HostRequestThrottle.Clock = () => _now;

            NetSession net = new NetSession();
            ModEntry.Net = net;
            SharedState.Set("VTMP.IsHost", true);
            SharedState.Set("VTMP.IsActive", true);
            var sync = new SaveSync(net);
            SaveSyncField.SetValue(null, sync);
            var host = (ModEntry)RuntimeHelpers.GetUninitializedObject(typeof(ModEntry));

            Throttle();

            // ── 1. SteamAuth Pending: никакой регистрации, Recovering-слот цел ─────────
            ResetHostWorld();
            string victimGuid = NewGuid();
            int victimPlayerId = SeedRecovering(77, victimGuid, "victim-nonce-1", "pending");
            SteamAuth.BeginOverride = (peer, hello, verified) => SteamAuth.Verdict.Pending;
            _now += 100f;
            InvokeHello(host, MakeHello(victimGuid, "attacker-nonce-1", "Attacker"), 88);
            Check("pending Hello: no operation stream / PlayerId for caller",
                OperationStreams.PlayerIdOf(88) == 0 && PlayerRegistry.PlayerIdOfPeer(88) == 0);
            Check("pending Hello: no roster entry / no HostPeerRegistry entry",
                PlayerRegistry.IdentityGuidOfPeer(88) == null && HostPeerRegistry.Find(88) == null
                && !SessionWhitelist.IsAdmitted(88));
            Check("pending Hello: Recovering slot is intact",
                PlayerRegistry.IdentityGuidOfPeer(77) == victimGuid
                && PlayerRegistry.PlayerIdOfPeer(77) == victimPlayerId
                && OperationStreams.PlayerIdOf(77) == victimPlayerId
                && HostPeerRegistry.Find(77) != null
                && HostPeerRegistry.Find(77).RecoveringUntil > 0);
            Check("pending Hello: PlayerId counter did not grow",
                OperationStreams.RegisterPeer(999, "probe-nonce-1", 0, NewGuid())
                && OperationStreams.PlayerIdOf(999) == victimPlayerId + 1);
            int nextIdAfterProbe = OperationStreams.PlayerIdOf(999) + 1;
            OperationStreams.ForgetPeer(999);

            // десять Pending-Hello с новыми nonce не должны никого регистрировать
            for (int i = 0; i < 10; i++)
            {
                _now += 1f;
                InvokeHello(host, MakeHello(victimGuid, "attacker-flood-" + i, "Attacker"), 89);
            }
            Check("10 pending Hellos: still no stream/roster/HostPeerRegistry for flooder",
                OperationStreams.PlayerIdOf(89) == 0 && PlayerRegistry.PlayerIdOfPeer(89) == 0
                && HostPeerRegistry.Find(89) == null && !SessionWhitelist.IsAdmitted(89));
            Check("10 pending Hellos: Recovering slot still intact",
                PlayerRegistry.IdentityGuidOfPeer(77) == victimGuid
                && OperationStreams.PlayerIdOf(77) == victimPlayerId
                && HostPeerRegistry.Find(77) != null);
            Check("10 pending Hellos: next player id unchanged",
                OperationStreams.RegisterPeer(999, "probe-nonce-2", 0, NewGuid())
                && OperationStreams.PlayerIdOf(999) == nextIdAfterProbe);
            OperationStreams.ForgetPeer(999);

            // ── 2. SteamAuth Failed: тоже ничего не регистрирует ─────────────────────
            ResetHostWorld();
            victimGuid = NewGuid();
            victimPlayerId = SeedRecovering(77, victimGuid, "victim-nonce-2", "failed");
            SteamAuth.BeginOverride = (peer, hello, verified) => SteamAuth.Verdict.Failed;
            _now += 100f;
            InvokeHello(host, MakeHello(victimGuid, "attacker-nonce-2", "Attacker"), 88);
            Check("failed Hello: no stream/roster for caller",
                OperationStreams.PlayerIdOf(88) == 0 && PlayerRegistry.PlayerIdOfPeer(88) == 0
                && HostPeerRegistry.Find(88) == null);
            Check("failed Hello: Recovering slot is intact",
                PlayerRegistry.IdentityGuidOfPeer(77) == victimGuid
                && OperationStreams.PlayerIdOf(77) == victimPlayerId
                && HostPeerRegistry.Find(77) != null);

            // ── 3. Whitelist отказывает (Steam auth Proceed): регистрации нет ────────
            ResetHostWorld();
            victimGuid = NewGuid();
            victimPlayerId = SeedRecovering(77, victimGuid, "victim-nonce-3", "whitelist");
            SteamAuth.BeginOverride = (peer, hello, verified) => SteamAuth.Verdict.Proceed;
            MpMeta.CurrentWhitelist.Enabled = true;
            _now += 100f;
            InvokeHello(host, MakeHello(victimGuid, "attacker-nonce-3", "Attacker"), 90);
            Check("whitelist-denied Hello: not admitted, no stream/roster",
                !SessionWhitelist.IsAdmitted(90) && OperationStreams.PlayerIdOf(90) == 0
                && PlayerRegistry.PlayerIdOfPeer(90) == 0 && HostPeerRegistry.Find(90) == null);
            Check("whitelist-denied Hello: Recovering slot is intact",
                PlayerRegistry.IdentityGuidOfPeer(77) == victimGuid
                && OperationStreams.PlayerIdOf(77) == victimPlayerId
                && HostPeerRegistry.Find(77) != null);
            MpMeta.CurrentWhitelist.Enabled = savedWhitelistEnabled;

            // ── 4. Допущенный (LAN/Proceed) Hello: регистрируется, dedup снимает слот ─
            // Полный OnClientJoined в patchtest недоступен: после допуска он зовёт
            // MpStrings.Get (Unity ECall, вне игры падает). Проверяем саму точку
            // регистрации AdmitHostPeer, порядок «допуск → AdmitHostPeer» — source-guard ниже.
            ResetHostWorld();
            victimGuid = NewGuid();
            victimPlayerId = SeedRecovering(77, victimGuid, "victim-nonce-4", "admitted");
            var admittedHello = MakeHello(victimGuid, "returning-nonce-4", "VictimAgain");
            Check("admitted peer: AdmitHostPeer succeeds", ModEntry.AdmitHostPeer(91, admittedHello));
            Check("admitted Hello: stream + PlayerId created",
                OperationStreams.PlayerIdOf(91) != 0 && PlayerRegistry.PlayerIdOfPeer(91) == OperationStreams.PlayerIdOf(91));
            Check("admitted Hello: roster entry carries confirmed identity",
                PlayerRegistry.IdentityGuidOfPeer(91) == victimGuid);
            Check("admitted Hello: Recovering slot of the same identity was deduplicated",
                PlayerRegistry.IdentityGuidOfPeer(77) == null
                && PlayerRegistry.PlayerIdOfPeer(77) == 0
                && OperationStreams.PlayerIdOf(77) == 0
                && HostPeerRegistry.Find(77) == null);
            Check("admitted Hello: dedup did not grow the PlayerId counter",
                OperationStreams.PlayerIdOf(91) == victimPlayerId + 1);

            // ── 5. Другая личность при допуске не трогает чужой Recovering-слот ──────
            ResetHostWorld();
            victimGuid = NewGuid();
            victimPlayerId = SeedRecovering(77, victimGuid, "victim-nonce-5", "other");
            string otherGuid = NewGuid();
            Check("admitted other identity: AdmitHostPeer succeeds",
                ModEntry.AdmitHostPeer(92, MakeHello(otherGuid, "other-nonce-5", "Other")));
            Check("admitted other identity: registered",
                OperationStreams.PlayerIdOf(92) != 0 && PlayerRegistry.IdentityGuidOfPeer(92) == otherGuid);
            Check("admitted other identity: Recovering slot preserved",
                PlayerRegistry.IdentityGuidOfPeer(77) == victimGuid
                && OperationStreams.PlayerIdOf(77) == victimPlayerId
                && HostPeerRegistry.Find(77) != null
                && HostPeerRegistry.Find(77).RecoveringUntil > 0);

            // ── 6. Source guards: registration site is admission-only ───────────────
            string root = FindRoot();
            string helloSource = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Handlers.Session.cs"));
            int handleAt = helloSource.IndexOf("private void HandleCase_Hello", StringComparison.Ordinal);
            int continueAt = helloSource.IndexOf("internal void ContinueHostHelloAfterAuth", handleAt, StringComparison.Ordinal);
            string handleBody = handleAt >= 0 && continueAt > handleAt
                ? helloSource.Substring(handleAt, continueAt - handleAt)
                : "";
            Check("source: HandleCase_Hello registers nobody (no RegisterPeer/HostAddPeer/dedup/summary)",
                handleBody.Length > 0
                && !Contains(handleBody, "RegisterPeer(")
                && !Contains(handleBody, "HostAddPeer(")
                && !Contains(handleBody, "DeduplicateRecoveringPeersForHello")
                && !Contains(handleBody, "OperationOutcomes.SendSummary"));
            int continueCallAt = handleBody.IndexOf("ContinueHostHelloAfterAuth(verdict, msg, senderPeerKey);", StringComparison.Ordinal);
            int fallbackForwardAt = handleBody.IndexOf("_saveSync?.HandleMessage(msg, senderPeerKey);", StringComparison.Ordinal);
            Check("source: HandleCase_Hello routes the version-matched Hello through ContinueHostHelloAfterAuth (single SaveSync fallthrough stays for version mismatch)",
                continueCallAt >= 0 && fallbackForwardAt > continueCallAt
                && CountOccurrences(handleBody, "_saveSync?.HandleMessage(msg, senderPeerKey);") == 1);
            string continueBody = continueAt >= 0 ? helloSource.Substring(continueAt) : "";
            int pendingGuardAt = continueBody.IndexOf("verdict != SteamAuth.Verdict.Proceed", StringComparison.Ordinal);
            int handleMessageAt = continueBody.IndexOf("_saveSync?.HandleMessage(msg, senderPeerKey);", StringComparison.Ordinal);
            Check("source: ContinueHostHelloAfterAuth returns for Pending before forwarding to SaveSync",
                pendingGuardAt >= 0 && handleMessageAt > pendingGuardAt);
            int admitDefAt = helloSource.IndexOf("internal static bool AdmitHostPeer", StringComparison.Ordinal);
            int registerAt = helloSource.IndexOf("OperationStreams.RegisterPeer", StringComparison.Ordinal);
            Check("source: OperationStreams.RegisterPeer only inside AdmitHostPeer",
                admitDefAt >= 0 && registerAt > admitDefAt
                && helloSource.IndexOf("OperationStreams.RegisterPeer", registerAt + 1, StringComparison.Ordinal) < 0);

            string pumpSource = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Net", "SaveSync", "SaveSync.Pump.cs"));
            int joinedAt = pumpSource.IndexOf("private void OnClientJoined", StringComparison.Ordinal);
            string joinedBody = joinedAt >= 0 ? pumpSource.Substring(joinedAt) : "";
            int whitelistAt = joinedBody.IndexOf("SessionWhitelist.CheckAdmission", StringComparison.Ordinal);
            int capacityAt = joinedBody.IndexOf("CapacityOf(senderKey", StringComparison.Ordinal);
            int markAdmittedAt = joinedBody.IndexOf("SessionWhitelist.MarkAdmitted(senderKey)", StringComparison.Ordinal);
            int admitCallAt = joinedBody.IndexOf("ModEntry.AdmitHostPeer(senderKey, hello)", StringComparison.Ordinal);
            Check("source: OnClientJoined calls AdmitHostPeer after whitelist/capacity/MarkAdmitted",
                whitelistAt >= 0 && capacityAt > whitelistAt && markAdmittedAt > capacityAt
                && admitCallAt > markAdmittedAt);
            Check("source: SaveSync.OnClientJoined is the only caller of ModEntry.AdmitHostPeer",
                admitCallAt >= 0
                && CountOccurrences(pumpSource, "ModEntry.AdmitHostPeer(") == 1
                && !Contains(helloSource, "AdmitHostPeer(senderKey")
                && !Contains(File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Net", "SaveSync", "SaveSync.Send.cs")), "AdmitHostPeer("));

            // ── 7. Source guard для transfer snapshot (VT205-01) ─────────────────────
            string transferSource = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Net", "SaveSync", "TransferCopies.cs"));
            Check("source: TransferCopies.Create saves under TransferPrivacy and no longer File.Copy's the host slot",
                Contains(transferSource, "using (TransferPrivacy.Begin())")
                && !Contains(transferSource, "File.Copy("));
        }
        catch (Exception ex)
        {
            Check("hello admission suite crashed: " + ex, false);
        }
        finally
        {
            SteamAuth.BeginOverride = savedBeginOverride;
            HostRequestThrottle.Clock = savedClock;
            HostRequestThrottle.Reset();
            MpMeta.CurrentWhitelist.Enabled = savedWhitelistEnabled;
            foreach (int peer in cleanupPeers)
            {
                SessionWhitelist.ForgetPeer(peer);
            }
            while (MultiplayerState.MainThreadActions.TryDequeue(out _))
            {
            }
            if (SaveSyncField != null) SaveSyncField.SetValue(null, savedSaveSync);
            typeof(SaveSync).GetField("_instance", StaticPrivate)?.SetValue(null, savedSyncInstance);
            ModEntry.Net = savedNet;
            SharedState.Set("VTMP.IsHost", savedHostFlag);
            SharedState.Set("VTMP.IsActive", savedActiveFlag);
            MultiplayerState.JoiningPeerKey = savedJoiningPeer;
            MultiplayerState.JoinReplay = savedJoinReplay;
            SessionController.Transition(savedRole, savedState, "hello-admission-test-restore");
            OperationStreams.OnWorldStarted();
            PlayerRegistry.Clear();
            HostPeerRegistry.Clear();
            SteamIdentityRegistry.Clear();
        }
        Console.WriteLine(_failed == 0 ? "HELLO-ADMISSION: ALL OK" : $"HELLO-ADMISSION: FAILURES {_failed}");
        return _failed == 0 ? 0 : 1;
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0, at = 0;
        while ((at = text.IndexOf(value, at, StringComparison.Ordinal)) >= 0)
        {
            count++;
            at += value.Length;
        }
        return count;
    }

    private static void InvokeHello(ModEntry host, NetMessage msg, int peerKey)
    {
        try
        {
            HandleHelloMethod.Invoke(host, new object[] { msg, peerKey });
        }
        catch (TargetInvocationException ex)
        {
            throw new InvalidOperationException("HandleCase_Hello threw: " + ex.InnerException, ex.InnerException);
        }
    }

    private static void Throttle()
    {
        Console.WriteLine("-- Hello throttle --");
        HostRequestThrottle.Reset();
        _now = 1000f;
        Check("throttle: first Hello on a connection is allowed",
            HostRequestThrottle.AllowHello(101, "10.0.0.1", 0));
        int allowedInBurst = 0;
        for (int i = 0; i < 10; i++)
        {
            if (HostRequestThrottle.AllowHello(101, "10.0.0.1", 0))
            {
                allowedInBurst++;
            }
        }
        Check("throttle: repeated Hello on one connection is dropped after the burst (2 left of 3)",
            allowedInBurst == 2);
        Check("throttle: another address is independent",
            HostRequestThrottle.AllowHello(102, "10.0.0.2", 0));
        _now += 5f;
        Check("throttle: connection bucket refills with time",
            HostRequestThrottle.AllowHello(101, "10.0.0.1", 0));

        // Переоткрытие TCP-соединений с тем же адресом не обнуляет окно: burst 20 на IP.
        HostRequestThrottle.Reset();
        _now = 2000f;
        int allowedFromOneIp = 0;
        for (int peer = 200; peer < 260; peer++)
        {
            if (HostRequestThrottle.AllowHello(peer, "10.0.0.5", 0))
            {
                allowedFromOneIp++;
            }
        }
        Check("throttle: per-IP bucket caps reconnect flood (20), not 60",
            allowedFromOneIp == 20);

        // SteamId-ведро: новые соединения одного аккаунта тоже ограничены.
        HostRequestThrottle.Reset();
        _now = 3000f;
        int allowedForOneAccount = 0;
        for (int peer = 300; peer < 340; peer++)
        {
            if (HostRequestThrottle.AllowHello(peer, null, 76561198000000001UL))
            {
                allowedForOneAccount++;
            }
        }
        Check("throttle: per-steamId bucket caps reconnect flood (10), not 40",
            allowedForOneAccount == 10);
        HostRequestThrottle.Reset();
        _now = 1000f;
    }
}
