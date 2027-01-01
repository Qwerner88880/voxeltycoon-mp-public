using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Newtonsoft.Json;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Письмо хоста и подключение, в которое оно ушло на самом деле
internal readonly record struct Outgoing(int Peer, NetMessage Message);

// Хост без игры: настоящий конвейер команд мода и гости, чьи ответы складываются в очередь.
// Dispose возвращает всё общее состояние мода как было.
internal sealed class HostBench : IDisposable
{
    private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance;

    private static readonly FieldInfo InstanceField = typeof(ModEntry).GetField("_instance", Any);
    private static readonly FieldInfo LastRetry = typeof(ModEntry).GetField("_lastDeferredCommandRetry", Any);
    private static readonly FieldInfo Running = typeof(OpJournal).GetField("_running", Any);
    private static readonly FieldInfo JournalPath = typeof(OpJournal).GetField("_journalPath", Any);

    public readonly IList Committed = (IList)typeof(OpJournal).GetField("_committed", Any).GetValue(null);
    public readonly ModEntry Instance = (ModEntry)RuntimeHelpers.GetUninitializedObject(typeof(ModEntry));

    private readonly Dictionary<int, Action<byte, byte[]>> _senders = new();
    private readonly Action _restore;

    public HostBench(ConcurrentQueue<Outgoing> sent, params int[] peers)
    {
        object instance = InstanceField.GetValue(null), lastRetry = LastRetry.GetValue(null);
        object running = Running.GetValue(null), path = JournalPath.GetValue(null);
        var committed = Committed.Cast<object>().ToArray();
        var queue = HostDeferredCommands.Queue.ToArray();
        var net = ModEntry.Net;
        string world = MultiplayerState.WorldInstanceId;
        bool joinReplay = MultiplayerState.JoinReplay, replaying = ModEntry.ReplayingJournal;
        bool host = SharedState.Get<bool>("VTMP.IsHost"), active = SharedState.Get<bool>("VTMP.IsActive");
        var (role, state) = (SessionController.Role, SessionController.State);
        _restore = () =>
        {
            ModEntry.Net = net;
            InstanceField.SetValue(null, instance);
            JournalPath.SetValue(null, path);
            ClearCommands();
            Running.SetValue(null, running);
            LastRetry.SetValue(null, lastRetry);
            foreach (object entry in committed) Committed.Add(entry);
            HostDeferredCommands.Queue.AddRange(queue);
            SharedState.Set("VTMP.IsHost", host);
            SharedState.Set("VTMP.IsActive", active);
            MultiplayerState.WorldInstanceId = world;
            MultiplayerState.JoinReplay = joinReplay;
            ModEntry.ReplayingJournal = replaying;
            SessionController.Transition(role, state, "host-bench-restore");
        };

        // части мода, которые в игре создаёт конструктор
        foreach (var part in typeof(ModEntry).GetFields(Any).Where(f => !f.IsStatic && f.IsInitOnly && f.FieldType.GetConstructor(Type.EmptyTypes) != null))
        {
            part.SetValue(Instance, Activator.CreateInstance(part.FieldType));
        }
        NetSession.StopOutbox();
        foreach (int peer in peers)
        {
            NetSession.PeerSenders.TryRemove(peer, out var saved);
            _senders[peer] = saved;
            NetSession.PeerSenders[peer] = (_, payload) => sent.Enqueue(new Outgoing(peer, JsonConvert.DeserializeObject<NetMessage>(Encoding.UTF8.GetString(payload))));
        }
        SharedState.Set("VTMP.IsHost", true);
        SharedState.Set("VTMP.IsActive", true);
        ModEntry.Net = new NetSession();
        MultiplayerState.JoinReplay = false;
        MultiplayerState.WorldInstanceId = null;
        ModEntry.ReplayingJournal = false;
        JournalPath.SetValue(null, null);
        SessionController.Transition(SessionRole.Host, SessionState.Hosting, "host-bench");
        InstanceField.SetValue(null, Instance);
        ClearCommands();
    }

    public void ClearCommands()
    {
        Committed.Clear();
        Running.SetValue(null, 1);
        HostDeferredCommands.Queue.Clear();
        LastRetry.SetValue(null, 0f);
    }

    public void Dispose()
    {
        NetSession.StopOutbox();
        foreach (var pair in _senders)
        {
            NetSession.PeerSenders.TryRemove(pair.Key, out _);
            if (pair.Value != null) NetSession.PeerSenders[pair.Key] = pair.Value;
        }
        _restore();
        HostPeerRegistry.Clear();
        PlayerRegistry.Clear();
        OperationStreams.OnWorldStarted();
        MutationJournal.Reset();
        MpTaint.Reset();
        MpOpContext.EndOp();
    }
}
