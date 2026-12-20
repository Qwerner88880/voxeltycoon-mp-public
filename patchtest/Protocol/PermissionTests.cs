using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Доказательства таблицы прав и deferred-пути: каждое право из классификации
// действительно даёт отказ в PermissionDeniedReasonOf; taint блокирует повтор;
// отзыв права завершает уже отложенную команду терминальным Rejected.
internal static class PermissionTests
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
        Console.WriteLine("-- Permissions / deferred --");
        try
        {
            CheckPermissionTable();
            CheckHandleGateWiring();
            CheckDeferredRetryGate();
            CheckDeferredRevocation();
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  permission suite crashed: " + ex);
            return 1;
        }
    }

    private static void CheckPermissionTable()
    {
        MethodInfo denied = typeof(ModEntry).GetMethod("PermissionDeniedReasonOf",
            BindingFlags.NonPublic | BindingFlags.Static);
        Check("PERM: PermissionDeniedReasonOf found", denied != null);
        if (denied == null)
        {
            return;
        }

        string[] names = Enum.GetNames(typeof(MsgRequiredPermission));
        var fields = new Dictionary<string, FieldInfo>();
        var saved = new Dictionary<string, bool>();
        try
        {
            foreach (string name in names)
            {
                if (name == "None")
                {
                    continue;
                }
                FieldInfo field = typeof(Permissions).GetField(name, BindingFlags.Public | BindingFlags.Static);
                Check("PERM: Permissions." + name + " exists", field != null);
                if (field == null)
                {
                    continue;
                }
                fields[name] = field;
                saved[name] = (bool)field.GetValue(null);
                field.SetValue(null, true);
            }

            var counts = new Dictionary<MsgRequiredPermission, int>();
            var noneTypes = new List<MsgType>();
            int commands = 0;
            foreach (var pair in MessageClassification.Entries)
            {
                MsgClassEntry entry = pair.Value;
                if ((entry.Flags & MsgClassFlags.Command) == 0)
                {
                    continue;
                }
                commands++;
                counts.TryGetValue(entry.Permission, out int count);
                counts[entry.Permission] = count + 1;
                if (entry.Permission == MsgRequiredPermission.None)
                {
                    noneTypes.Add(pair.Key);
                    Check("PERM: None-command has no permission reason (" + pair.Key + ")",
                        string.IsNullOrEmpty((string)denied.Invoke(null, new object[] { pair.Key })));
                    continue;
                }
                if (!fields.TryGetValue(entry.Permission.ToString(), out FieldInfo field))
                {
                    Check("PERM: field for " + entry.Permission + " (" + pair.Key + ")", false);
                    continue;
                }
                field.SetValue(null, false);
                string reason = (string)denied.Invoke(null, new object[] { pair.Key });
                Check("PERM: " + pair.Key + " denied without " + entry.Permission,
                    !string.IsNullOrEmpty(reason));
                field.SetValue(null, true);
                Check("PERM: " + pair.Key + " allowed with " + entry.Permission + " on",
                    string.IsNullOrEmpty((string)denied.Invoke(null, new object[] { pair.Key })));
            }

            Check("PERM: exactly 36 command types", commands == 36);
            Check("PERM: exactly one None-command", noneTypes.Count == 1);
            Check("PERM: the only None-command is RemovalCancel",
                noneTypes.Count == 1 && noneTypes[0] == MsgType.RemovalCancel);
            foreach (MsgRequiredPermission permission in Enum.GetValues(typeof(MsgRequiredPermission)))
            {
                counts.TryGetValue(permission, out int count);
                Check("PERM: enum value " + permission + " is used", permission == MsgRequiredPermission.None || count > 0);
            }
            CheckPermissionCount(counts, MsgRequiredPermission.Buildings, 9);
            CheckPermissionCount(counts, MsgRequiredPermission.Vehicles, 8);
            CheckPermissionCount(counts, MsgRequiredPermission.Demolish, 5);
            CheckPermissionCount(counts, MsgRequiredPermission.Finance, 4);
            CheckPermissionCount(counts, MsgRequiredPermission.Tracks, 3);
            CheckPermissionCount(counts, MsgRequiredPermission.RegionLicense, 2);
            CheckPermissionCount(counts, MsgRequiredPermission.Electrification, 2);
            CheckPermissionCount(counts, MsgRequiredPermission.Research, 1);
            CheckPermissionCount(counts, MsgRequiredPermission.Terrain, 1);
        }
        finally
        {
            foreach (var pair in saved)
            {
                fields[pair.Key].SetValue(null, pair.Value);
            }
        }
    }

    private static void CheckPermissionCount(Dictionary<MsgRequiredPermission, int> counts,
        MsgRequiredPermission permission, int expected)
    {
        counts.TryGetValue(permission, out int actual);
        Check("PERM: " + permission + " count " + actual + " == " + expected, actual == expected);
    }

    private static void CheckHandleGateWiring()
    {
        string path = null;
        string folder = AppContext.BaseDirectory;
        for (int i = 0; i < 10 && folder != null && path == null; i++)
        {
            string candidate = Path.Combine(folder, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Dispatch.cs");
            if (File.Exists(candidate))
            {
                path = candidate;
            }
            folder = Directory.GetParent(folder)?.FullName;
        }
        Check("PERM: ModEntry.Dispatch.cs found for gate assertion", path != null);
        if (path == null)
        {
            return;
        }
        string source = File.ReadAllText(path);
        Match gate = Regex.Match(source,
            @"if\s*\(\s*HostApplySide\s*&&\s*!ReplayingJournal\s*\)\s*\{([\s\S]*?)\}");
        Check("PERM: Dispatch.Handle has HostApplySide && !ReplayingJournal gate", gate.Success);
        Check("PERM: Handle gate body calls PermissionDeniedReasonOf(msg.Type)",
            gate.Success && gate.Groups[1].Value.Contains("PermissionDeniedReasonOf(msg.Type)"));
    }

    private static void CheckDeferredRetryGate()
    {
        Check("DEFERRED: tainted host does not retry",
            !ModEntry.ShouldRunDeferredRetry(commandsBlocked: true, pendingCount: 1, now: 100f, lastRetryAt: 0f));
        Check("DEFERRED: empty queue does not retry",
            !ModEntry.ShouldRunDeferredRetry(commandsBlocked: false, pendingCount: 0, now: 100f, lastRetryAt: 0f));
        Check("DEFERRED: retry interval still applies",
            !ModEntry.ShouldRunDeferredRetry(commandsBlocked: false, pendingCount: 1, now: 100f, lastRetryAt: 95f));
        Check("DEFERRED: due retry is allowed when not tainted",
            ModEntry.ShouldRunDeferredRetry(commandsBlocked: false, pendingCount: 1, now: 100f, lastRetryAt: 90f));
    }

    private static void CheckDeferredRevocation()
    {
        const int peerKey = 88001;
        const string nonce = "permissions-revoke-test";
        const long seq = 1;
        FieldInfo listField = typeof(ModEntry).GetField("_deferredCommands",
            BindingFlags.NonPublic | BindingFlags.Static);
        FieldInfo buildings = typeof(Permissions).GetField("Buildings", BindingFlags.Public | BindingFlags.Static);
        Check("DEFERRED: private queue field found", listField != null && buildings != null);
        if (listField == null || buildings == null)
        {
            return;
        }
        var list = (IList)listField.GetValue(null);
        var saved = new ArrayList();
        foreach (object item in list)
        {
            saved.Add(item);
        }
        NetSession savedNet = ModEntry.Net;
        bool savedHost = SharedState.Get<bool>("VTMP.IsHost");
        bool savedActive = SharedState.Get<bool>("VTMP.IsActive");
        bool savedBuildings = (bool)buildings.GetValue(null);
        try
        {
            list.Clear();
            OperationStreams.OnWorldStarted();
            OperationStreams.RegisterPeer(peerKey, nonce);
            string hash = OperationStreams.HashOf("{}");
            Check("DEFERRED: test stream begins",
                OperationStreams.Begin(peerKey, nonce, seq, hash, out _) == OperationStreams.Verdict.Proceed);
            OperationStreams.Defer(peerKey, nonce, seq);
            Check("DEFERRED: test operation is deferred", OperationStreams.IsDeferred(peerKey, nonce, seq));

            Type cmdType = typeof(ModEntry).GetNestedType("DeferredCommand", BindingFlags.NonPublic);
            object cmd = cmdType == null ? null : Activator.CreateInstance(cmdType, true);
            Check("DEFERRED: DeferredCommand instance created", cmd != null);
            if (cmd == null)
            {
                return;
            }
            BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            cmdType.GetField("Msg", instance).SetValue(cmd, new NetMessage
            {
                Type = MsgType.BuildIntent,
                JoinNonce = nonce,
                OpSeq = seq
            });
            cmdType.GetField("Json", instance).SetValue(cmd, "{}");
            cmdType.GetField("PeerKey", instance).SetValue(cmd, peerKey);
            cmdType.GetField("Hash", instance).SetValue(cmd, hash);
            cmdType.GetField("QueuedAt", instance).SetValue(cmd, 0f);
            cmdType.GetField("Bytes", instance).SetValue(cmd, 1L);
            list.Add(cmd);

            ModEntry.Net = new NetSession();
            SharedState.Set("VTMP.IsHost", true);
            SharedState.Set("VTMP.IsActive", true);
            buildings.SetValue(null, false);
            ModEntry.RevalidateDeferredAgainstPermissions();

            Check("DEFERRED: revoked right removes pending command", list.Count == 0);
            Check("DEFERRED: revoked right closes operation as not deferred",
                !OperationStreams.IsDeferred(peerKey, nonce, seq));
            Check("DEFERRED: revoked operation is terminal rejected",
                OperationStreams.Begin(peerKey, nonce, seq, hash, out _) == OperationStreams.Verdict.DuplicateRejected);
        }
        finally
        {
            buildings.SetValue(null, savedBuildings);
            SharedState.Set("VTMP.IsHost", savedHost);
            SharedState.Set("VTMP.IsActive", savedActive);
            ModEntry.Net = savedNet;
            list.Clear();
            foreach (object item in saved)
            {
                list.Add(item);
            }
            OperationStreams.OnWorldStarted();
        }
    }
}
