using System;
using System.Diagnostics;
using System.Threading;
using Newtonsoft.Json;
using VoxelTycoonMP.Net;

namespace ProtocolTest;

// Двухпроцессный headless-тест сетевого слоя мода (у каждой стороны свой AppDomain,
// как в двух копиях игры). Запуск: ProtocolTest host <port> / ProtocolTest client <port>.
internal static class Program
{
    private static int _failures;

    // Отложенные сообщения: прочитанные из Inbox, но не совпавшие с ожидаемым типом.
    private static readonly System.Collections.Generic.List<string> _stash = new();

    private static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.WriteLine("usage: ProtocolTest host|client <port>");
            return 2;
        }
        // опечатка в роли раньше молча уводила процесс в RunClient и зависала до таймаута
        string role = args[0];
        if (role != "host" && role != "client")
        {
            Console.WriteLine("usage: ProtocolTest host|client <port>  (unknown role: '" + role + "')");
            return 2;
        }
        Environment.SetEnvironmentVariable("VTMP_VERBOSE", "1");
        return role == "host" ? RunHost(int.Parse(args[1])) : RunClient(int.Parse(args[1]));
    }

    private static int RunHost(int port)
    {
        byte[] streamPayload = MakePayload();
        NetSession host = new NetSession();
        host.StartHost(port);
        if (!WaitFor(() => host.IsConnected, 10000))
        {
            return Fail("host: client never connected");
        }

        NetMessage hello = ExpectJson(host, MsgType.Hello);
        Check("hello payload", hello != null && hello.PlayerName == "tester" && hello.ProtocolVersion == MpLog.Version);

        // В игре единственная точка допуска ставит эту отметку после проверок Hello; без неё
        // хост не рассылает состояние соединению — так же, как и соединению до Hello
        VoxelTycoonMP.SessionWhitelist.MarkAdmitted(1);

        host.Broadcast(JsonConvert.SerializeObject(new NetMessage { Type = MsgType.TimeSync, TimeScale = 2f }));

        byte[] got = ExpectStream(host, 10000);
        Check("stream frame intact", got != null && got.Length == streamPayload.Length && got[0] == 7);

        int received = CountMessages(host, MsgType.CursorPosition, 200, 15000);
        Check("200 ordered small events", received == 200);

        NetMessage chunk = ExpectJson(host, MsgType.SaveChunk, 20000);
        Check("300KB frame intact", chunk != null && chunk.ChunkDataBase64 != null && chunk.ChunkDataBase64.Length == 400000);

        host.Stop();
        return Done();
    }

    private static int RunClient(int port)
    {
        byte[] payload = MakePayload();
        NetSession client = new NetSession();
        client.StartClient("127.0.0.1", port, 5000);
        Check("client connected", client.IsConnected && !client.IsHost);

        client.SendToHost(JsonConvert.SerializeObject(new NetMessage
        {
            Type = MsgType.Hello,
            PlayerName = "tester",
            ProtocolVersion = MpLog.Version, BuildId = MpLog.BuildId
        }));

        NetMessage time = ExpectJson(client, MsgType.TimeSync, 10000);
        Check("timesync received", time != null && Math.Abs(time.TimeScale - 2f) < 0.001f);

        client.SendToHostStream(payload);

        for (int i = 0; i < 200; i++)
        {
            client.SendToHost(JsonConvert.SerializeObject(new NetMessage { Type = MsgType.CursorPosition, X = i }));
        }

        client.SendToHost(JsonConvert.SerializeObject(new NetMessage
        {
            Type = MsgType.SaveChunk,
            ChunkDataBase64 = Convert.ToBase64String(new byte[300000]),
            ChunkIndex = 0,
            ChunkCount = 1
        }));

        bool disconnectSeen = WaitFor(() => client.ConsumeHostDisconnected(), 25000);
        Check("client detects host disconnect", disconnectSeen);
        return Done();
    }

    private static byte[] MakePayload()
    {
        byte[] payload = new byte[5000];
        new Random(42).NextBytes(payload);
        payload[0] = 7;
        return payload;
    }

    private static NetMessage ExpectJson(NetSession session, MsgType type, int timeoutMs = 5000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            for (int i = 0; i < _stash.Count; i++)
            {
                NetMessage stashed = JsonConvert.DeserializeObject<NetMessage>(_stash[i]);
                if (stashed.Type == type)
                {
                    _stash.RemoveAt(i);
                    return stashed;
                }
            }
            while (NetSession.TryDequeueInbox(out string json))
            {
                // Inbox несёт префикс "generation|peerKey|" — срезаем до десериализации.
                NetSession.ParseGenerationAndPeerTag(ref json, out _);
                NetMessage msg = JsonConvert.DeserializeObject<NetMessage>(json);
                if (msg.Type == type)
                {
                    return msg;
                }
                _stash.Add(json);
            }
            Thread.Sleep(10);
        }
        return null;
    }

    private static byte[] ExpectStream(NetSession session, int timeoutMs)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (session.StreamInbox.TryDequeue(out byte[] frame))
            {
                return frame;
            }
            Thread.Sleep(10);
        }
        return null;
    }

    private static int CountMessages(NetSession session, MsgType type, int expectedCount, int timeoutMs)
    {
        int received = 0;
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (received < expectedCount && DateTime.UtcNow < deadline)
        {
            while (NetSession.TryDequeueInbox(out string json))
            {
                NetSession.ParseGenerationAndPeerTag(ref json, out _);
                NetMessage msg = JsonConvert.DeserializeObject<NetMessage>(json);
                if (msg.Type == type && msg.X == received)
                {
                    received++;
                }
                else
                {
                    _stash.Add(json);
                }
            }
            Thread.Sleep(5);
        }
        return received;
    }

    private static bool WaitFor(Func<bool> condition, int timeoutMs)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition())
            {
                return true;
            }
            Thread.Sleep(20);
        }
        return false;
    }

    private static int Fail(string name)
    {
        Console.WriteLine("  FAIL  " + name);
        return 1;
    }

    private static int Done()
    {
        Console.WriteLine(_failures == 0 ? "SIDE OK" : _failures + " FAILURES");
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(string name, bool passed)
    {
        Console.WriteLine((passed ? "  PASS  " : "  FAIL  ") + name);
        if (!passed)
        {
            _failures++;
        }
    }
}
