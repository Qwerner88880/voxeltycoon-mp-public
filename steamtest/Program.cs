// Этап 0 (путь B): песочница SteamNetworkingSockets. Мод не трогается.
//
// Доказывает механизм до миграции NetSession:
//  1) SteamAPI.Init + InitRelayNetworkAccess;
//  2) CreateListenSocketP2PWithID (host) / ConnectP2P (client);
//  3) статусы через SteamNetConnectionStatusChangedCallback_t
//     (Connecting → AcceptConnection, ClosedByPeer → CloseConnection);
//  4) SendMessageToConnection / ReceiveMessagesOnConnection (poll по тику,
//     не блокирующее чтение);
//  5) SteamNetworkingSockets.RunCallbacks() крутится ОТДЕЛЬНО от
//     SteamAPI.RunCallbacks() — помечено в логе.
//
// Запуск: SteamTest host | SteamTest client [steamId64]
// Два процесса одной машины; без аргумента клиент соединяется к собственному
// SteamID (один аккаунт — loopback P2P).
using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using Steamworks;

internal static class Program
{
	private const int SendReliable = 8; // k_nSteamNetworkingSend_Reliable (в этой версии Steamworks.NET константы нет)
	private static Callback<SteamNetConnectionStatusChangedCallback_t> _statusCallback;
	private static HSteamNetConnection _peerConn;
	private static HSteamListenSocket _listenSocket;
	private static readonly System.Collections.Generic.List<string> Failures = new System.Collections.Generic.List<string>();
	private static bool _connected;
	private static bool _receivedExpected;
	private static bool _snsRunCallbacksFired;

	private static int Main(string[] args)
	{
		if (args.Length < 1 || (args[0] != "host" && args[0] != "client"))
		{
			Console.WriteLine("usage: SteamTest host | SteamTest client [steamId64]");
			return 2;
		}
		bool isHost = args[0] == "host";

		try
		{
			if (!SteamAPI.Init())
			{
				Console.WriteLine("FAIL  SteamAPI.Init() returned false (Steam not running / steam_appid.txt missing?)");
				return 1;
			}
			Console.WriteLine("PASS  SteamAPI.Init");
		}
		catch (Exception ex)
		{
			Console.WriteLine("FAIL  SteamAPI.Init threw: " + ex.Message);
			return 1;
		}

		try
		{
			SteamNetworkingUtils.InitRelayNetworkAccess();
			Console.WriteLine("PASS  InitRelayNetworkAccess");
		}
		catch (Exception ex)
		{
			Fail("InitRelayNetworkAccess: " + ex.Message);
		}

		ulong selfId = SteamUser.GetSteamID().m_SteamID;
		Console.WriteLine("INFO  self steamId=" + selfId);

		_statusCallback = Callback<SteamNetConnectionStatusChangedCallback_t>.Create(OnConnectionStatus);

		var deadline = Stopwatch.StartNew();
		try
		{
			_isClient = !isHost;
			if (isHost)
			{
				RunHost(deadline);
			}
			else
			{
				ulong targetId = args.Length >= 2 ? ulong.Parse(args[1]) : selfId;
				RunClient(deadline, targetId);
			}
		}
		catch (Exception ex)
		{
			Fail("runtime: " + ex);
		}
		finally
		{
			Cleanup();
			_statusCallback?.Dispose();
			SteamAPI.Shutdown();
		}

		Console.WriteLine(_receivedExpected ? "  HOST-SIDE OK" : "  SIDE INCOMPLETE");
		Console.WriteLine((_receivedExpected && Failures.Count == 0 && _connected) ? "STEAMTEST OK" : "STEAMTEST FAILURES: " + string.Join("; ", Failures.ToArray()));
		return (_receivedExpected && Failures.Count == 0 && _connected) ? 0 : 1;
	}

	private static void RunHost(Stopwatch deadline)
	{
		_listenSocket = SteamNetworkingSockets.CreateListenSocketP2P(0, 0, new SteamNetworkingConfigValue_t[0]);
		Console.WriteLine("PASS  CreateListenSocketP2P handle=" + _listenSocket.m_HSteamListenSocket);
		if (_listenSocket.m_HSteamListenSocket == -1)
		{
			Fail("listen socket invalid");
			return;
		}
		// Хост ждёт: Connecting→Accept→Connected→получить "ping"→ответить "pong".
		while (deadline.ElapsedMilliseconds < 120_000 && !_receivedExpected && Failures.Count == 0)
		{
			Pump();
			Thread.Sleep(33);
		}
		if (!_connected)
		{
			Fail("host: no connection within timeout");
		}
	}

	private static void RunClient(Stopwatch deadline, ulong targetId)
	{
		SteamNetworkingIdentity identity = default(SteamNetworkingIdentity);
		identity.SetSteamID64(targetId);
		_peerConn = SteamNetworkingSockets.ConnectP2P(ref identity, 0, 0, new SteamNetworkingConfigValue_t[0]);
		Console.WriteLine("PASS  ConnectP2P -> " + targetId + " handle=" + _peerConn.m_HSteamNetConnection);
		if (_peerConn.m_HSteamNetConnection == -1)
		{
			Fail("ConnectP2P invalid handle");
			return;
		}
		_hasPeerConn = true;
		bool sent = false;
		while (deadline.ElapsedMilliseconds < 120_000 && !_receivedExpected && Failures.Count == 0)
		{
			Pump();
			if (_connected && !sent)
			{
				Send("ping");
				sent = true;
			}
			Thread.Sleep(33);
		}
		if (!sent)
		{
			Fail("client: never connected to send");
		}
	}

	/// <summary>Тик: ДВА отдельных RunCallbacks + poll приёма.</summary>
	private static long _lastDiagStamp;
	private static bool _isClient;
	private static bool _hasPeerConn;

	private static void Pump()
	{
		SteamAPI.RunCallbacks();
		SteamNetworkingSockets.RunCallbacks();
		_snsRunCallbacksFired = true;
		if (_hasPeerConn && _peerConn.m_HSteamNetConnection != -1)
		{
			PollMessages(_peerConn);
			long now = Stopwatch.GetTimestamp();
			if (now - _lastDiagStamp > Stopwatch.Frequency * 5)
			{
				_lastDiagStamp = now;
				try
				{
					SteamNetConnectionInfo_t info;
					SteamNetworkingSockets.GetConnectionInfo(_peerConn, out info);
					Console.WriteLine("DIAG  conn#" + _peerConn.m_HSteamNetConnection + " state=" + info.m_eState
						+ (_isClient ? " (client)" : " (host)"));
				}
				catch (Exception ex)
				{
					Console.WriteLine("DIAG  failed: " + ex.Message);
				}
			}
		}
	}

	private static unsafe void PollMessages(HSteamNetConnection conn)
	{
		IntPtr[] buffer = new IntPtr[16];
		int count = SteamNetworkingSockets.ReceiveMessagesOnConnection(conn, buffer, buffer.Length);
		for (int i = 0; i < count; i++)
		{
			SteamNetworkingMessage_t msg = SteamNetworkingMessage_t.FromIntPtr(buffer[i]);
			try
			{
				string text = msg.m_pData == IntPtr.Zero ? "<null>" : Encoding.UTF8.GetString((byte*)msg.m_pData, msg.m_cbSize);
				Console.WriteLine("RECV  \"" + text + "\" (" + msg.m_cbSize + " bytes)");
				if (text == "ping")
				{
					Send("pong");
					// Роль хоста завершена: ping получен, pong отправлен успешно —
					// хосту дальше нечего ждать, "pong" ему никто не пришлёт.
					_receivedExpected = true;
				}
				else if (text == "pong")
				{
					_receivedExpected = true;
				}
			}
			finally
			{
				// Эта версия Steamworks.NET не даёт инстанс-метода Release() —
				// нужен статический вариант, принимающий исходный IntPtr.
				SteamNetworkingMessage_t.Release(buffer[i]);
			}
		}
	}

	private static unsafe void Send(string text)
	{
		byte[] bytes = Encoding.UTF8.GetBytes(text);
		fixed (byte* p = bytes)
		{
			EResult result = SteamNetworkingSockets.SendMessageToConnection(_peerConn, (IntPtr)p, (uint)bytes.Length, SendReliable, out long outMessage);
			Console.WriteLine((result == EResult.k_EResultOK ? "PASS  " : "FAIL  ") + "SendMessageToConnection \"" + text + "\" -> " + result);
			if (result != EResult.k_EResultOK)
			{
				Fail("send " + text + ": " + result);
			}
		}
	}

	private static void OnConnectionStatus(SteamNetConnectionStatusChangedCallback_t status)
	{
		Console.WriteLine("CONN  #" + status.m_hConn.m_HSteamNetConnection
			+ " " + status.m_eOldState + " -> " + status.m_info.m_eState
			+ " remote=" + status.m_info.m_identityRemote.GetSteamID64());
		switch (status.m_info.m_eState)
		{
			case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting:
				if (_listenSocket.m_HSteamListenSocket != 0 && _listenSocket.m_HSteamListenSocket != -1)
				{
					EResult accept = SteamNetworkingSockets.AcceptConnection(status.m_hConn);
					Console.WriteLine((accept == EResult.k_EResultOK ? "PASS  " : "FAIL  ") + "AcceptConnection -> " + accept);
					if (accept != EResult.k_EResultOK)
					{
						Fail("accept: " + accept);
					}
				}
				break;
			case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected:
				_connected = true;
				_peerConn = status.m_hConn;
				_hasPeerConn = true;
				break;
			case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer:
			case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ProblemDetectedLocally:
				Console.WriteLine("INFO  connection closed: " + status.m_info.m_eState);
				SteamNetworkingSockets.CloseConnection(status.m_hConn, 0, "closed", false);
				break;
		}
	}

	private static void Cleanup()
	{
		try
		{
			if (_hasPeerConn && _peerConn.m_HSteamNetConnection != -1)
			{
				SteamNetworkingSockets.CloseConnection(_peerConn, 0, "bye", false);
			}
			if (_listenSocket.m_HSteamListenSocket != 0 && _listenSocket.m_HSteamListenSocket != -1)
			{
				SteamNetworkingSockets.CloseListenSocket(_listenSocket);
			}
		}
		catch
		{
		}
		if (!_snsRunCallbacksFired)
		{
			Fail("SteamNetworkingSockets.RunCallbacks never executed");
		}
		else
		{
			Console.WriteLine("PASS  SteamNetworkingSockets.RunCallbacks executed separately from SteamAPI.RunCallbacks");
		}
	}

	private static void Fail(string reason)
	{
		Console.WriteLine("FAIL  " + reason);
		Failures.Add(reason);
	}
}
