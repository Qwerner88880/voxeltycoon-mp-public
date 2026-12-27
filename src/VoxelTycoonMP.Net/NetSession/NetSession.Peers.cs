using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace VoxelTycoonMP.Net;

// Жизненный цикл соединений: регистрация делегатов пира, старт хоста/клиента, accept-loop, реконнект, Stop, отключения.
public partial class NetSession
{
	public static ConcurrentDictionary<int, Action> PeerClosers =>
		GetShared("VTMP.PeerClosers", () => new ConcurrentDictionary<int, Action>());

	public static ConcurrentDictionary<int, string> PeerDescs => GetShared("VTMP.PeerDescs", () => new ConcurrentDictionary<int, string>());

	public static ConcurrentDictionary<int, Action> PeerPollers =>
		GetShared("VTMP.PeerPollers", () => new ConcurrentDictionary<int, Action>());

	internal static void RegisterPeerDelegates(int peerKey, object token, Action<byte, byte[]> send, Action close, Action poll,
		string description, ulong steamId = 0)
	{
		try
		{
			Liveness.NoteConnected(peerKey, LivenessNow());
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("NetSession.RegisterPeerDelegates: Liveness.NoteConnected", swallowed);
		}
		PeerObjects[peerKey] = token;
		PeerSenders[peerKey] = send;
		PeerClosers[peerKey] = close;
		if (poll != null)
		{
			PeerPollers[peerKey] = poll;
		}
		PeerDescs[peerKey] = description ?? "";
		if (steamId != 0)
		{
			PeerSteamIds[peerKey] = steamId;
		}
	}

	private static void UnregisterPeerDelegates(int peerKey)
	{
		// per-peer очистка при одиночном дисконнекте: раньше записи жили
		// до Stop() целиком (медленная утечка на длинных сессиях с join/leave)
		LatestPositionSeqPerPeer.TryRemove(peerKey, out var _);
		LatestFullPositionSeqPerPeer.TryRemove(peerKey, out var _);
		PositionPendingPerPeer.TryRemove(peerKey, out var _);
		// бокс завершается ошибкой «peer gone», а не выбрасывается молча:
		// иначе блокирующий отправитель висел на ObDone.Wait все 130 секунд
		DrainPeerOutbox(peerKey);
		PeerObjects.TryRemove(peerKey, out var _);
		PeerSenders.TryRemove(peerKey, out var _);
		PeerClosers.TryRemove(peerKey, out var removed);
		PeerDescs.TryRemove(peerKey, out var _);
		PeerPollers.TryRemove(peerKey, out removed);
		PeerSteamIds.TryRemove(peerKey, out var _);
		try
		{
			CloseBulk(peerKey);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("NetSession.UnregisterPeerDelegates: CloseBulk", swallowed);
		}
	}

	/// <summary>IP-адрес TCP-пира (без порта) или null: у Steam-пиров его нет. Нужен там, где личность
	/// игрока по TCP не подтверждена — guid из Hello присылает сам клиент и меняется при каждом входе.</summary>
	public static string PeerTcpAddressOf(int peerKey)
	{
		if (!PeerDescs.TryGetValue(peerKey, out string description) || description == null
			|| !description.StartsWith("tcp-peer:", StringComparison.Ordinal))
		{
			return null;
		}
		return TcpHostPart(description.Substring("tcp-peer:".Length));
	}

	/// <summary>«1.2.3.4:5555» -> «1.2.3.4»; «[::1]:5555» -> «::1»; без порта возвращается как есть.</summary>
	internal static string TcpHostPart(string endpoint)
	{
		if (string.IsNullOrEmpty(endpoint))
		{
			return null;
		}
		if (endpoint[0] == '[')
		{
			int close = endpoint.IndexOf(']');
			return close > 1 ? endpoint.Substring(1, close - 1) : null;
		}
		int colon = endpoint.LastIndexOf(':');
		return colon > 0 && endpoint.IndexOf(':') == colon ? endpoint.Substring(0, colon) : endpoint;
	}

	public static ulong PeerSteamIdOf(int peerKey)
	{
		// Ключ 0 — слот ХОСТА у клиента: PeerSteamIds[0] заполняется в
		// RegisterPeerDelegates при коннекте, и без него клиентский bulk-канал
		// передачи сейва (P2P порт 1) не открывался ВООБЩЕ — PeerSteamIdOf(0)
		// всегда возвращал 0 из-за гварда, вся передача шла по главному каналу.
		// На хосте слот 0 ничем не заполнен — TryGetValue честно вернёт false.
		if (!PeerSteamIds.TryGetValue(peerKey, out var steamId))
		{
			return 0;
		}
		return steamId;
	}

	public static void SendVersionMismatchAndDisconnect(int peerKey, NetMessage clientHello)
	{
		string reason =
			$"version/build mismatch: proto {clientHello?.ProtocolVersion.ToString() ?? "?"}/{MpLog.Version} build "
				+ $"{clientHello?.BuildId ?? "?"}/{MpLog.BuildId} game {clientHello?.GameVersion ?? "?"}/{ModCompatibility.GameVersion()}";
		RejectAndDisconnect(peerKey, () =>
		{
			string json = MpJson.Serialize(new NetMessage
			{
				Type = MsgType.VersionMismatch,
				ProtocolVersion = MpLog.Version,
				BuildId = MpLog.BuildId,
				GameVersion = ModCompatibility.GameVersion()
			});
			SendControlFrameBeforeClose(peerKey, json, "VersionMismatch");
		}, reason);
	}

	public static void SendAdmissionDeniedAndDisconnect(int peerKey, string reasonCode)
	{
		string reason = $"admission denied: {reasonCode ?? "?"}";
		RejectAndDisconnect(peerKey, () =>
		{
			string json = MpJson.Serialize(new NetMessage
			{
				Type = MsgType.AdmissionDenied,
				Reason = reasonCode
			});
			SendControlFrameBeforeClose(peerKey, json, "AdmissionDenied");
		}, reason);
	}

	/// <summary>Reject-отправка + гарантированный разрыв, В ФОНЕ: ожидание постановки
	/// кадра в транспорт занимает до ~1.65с — на главном потоке (ручной кик из
	/// вайтлиста) это замирало кадр, на pump-потоке — обработку Hello. DisconnectPeer
	/// потокобезопасен (вызывается и из воркера outbox при ошибках отправки).</summary>
	private static void RejectAndDisconnect(int peerKey, Action sendReject, string reason)
	{
		ThreadPool.QueueUserWorkItem(_ =>
		{
			try
			{
				if (PeerSenders.ContainsKey(peerKey))
				{
					try
					{
						sendReject();
					}
					catch (Exception ex)
					{
						MpLog.Dbg($"Reject send failed: {ex.Message}");
					}
				}
			}
			finally
			{
				DisconnectPeer(peerKey, reason);
			}
		});
	}

	/// <summary>Отправка последнего кадра ПЕРЕД закрытием соединения (reject-причины).
	/// Раньше кадр становился в асинхронную очередь, а DisconnectPeer сразу рвал
	/// транспорт: к проходу worker'а отправителя уже не было, клиент видел «чистый
	/// разрыв» без объяснения (на проверке: sent=0 при неотработавшем
	/// worker). Здесь ждём bounded-время фактической постановки кадра в транспорт
	/// (успешный Send ⇒ байты вошли в TCP-поток / в надёжную очередь SNS) и лишь
	/// потом возвращаемся к disconnect. Остаточный риск: SNS может не успеть
	/// передать надёжную очередь до закрытия без linger — короткий грейс ниже
	/// закрывает типичный случай; полноценный linger-путь требует смены сигнатуры
	/// делегата PeerClosers и оставлен осознанно.</summary>
	private static void SendControlFrameBeforeClose(int peerKey, string json, string context)
	{
		try
		{
			byte[] payload = Encoding.UTF8.GetBytes(json);
			object[] outboxItem = new object[ItemLength]
			{
				peerKey,
				FrameKindJson,
				payload,
				new ManualResetEventSlim(initialState: false),
				new Exception[1],
				context ?? "",
				-1,
				null, // ItemCancel: слот зарезервирован, отмена идёт CAS ItemTryCancel
				new int[1],
				DateTime.UtcNow.Ticks,
				0,
				0L
			};
			object[] peerOutbox = GetPeerOutbox(peerKey);
			if (TryEnqueueOutboxItem(peerKey, peerOutbox, outboxItem, hiLane: true, out string rejectReason))
			{
				NoteTxBytes(FrameKindJson, payload.Length + 9);
				EnsureOutboxWorker();
			}
			else
			{
				MpLog.Dbg($"{context}: outbox refused before-close frame: {rejectReason}");
			}
			if (ObDone(outboxItem).Wait(1500))
			{
				if (ObErr(outboxItem)[0] != null)
				{
					MpLog.Dbg($"{context} before-close send failed: {ObErr(outboxItem)[0].Message}");
				}
			}
			else if (ItemTryCancel(outboxItem))
			{
				MpLog.Info($"{context}: кадр не ушёл за 1.5с — отменён, закрываем без причины");
			}
			else
			{
				ObDone(outboxItem).Wait(250);
			}
			// короткий грейс на flush транспорта до закрытия
			Thread.Sleep(150);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SendControlFrameBeforeClose failed: {ex.Message}");
		}
	}

	public static void DisconnectPeer(int peerKey, string reason)
	{
		Liveness.NoteGone(peerKey);
		if (PeerObjects.ContainsKey(peerKey))
		{
			MpLog.Info($"NET DisconnectPeer {peerKey}: {reason}");
			try
			{
				PeerClosers[peerKey]?.Invoke();
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"NetSession.DisconnectPeer failed: {exNet.Message}");
			}
			UnregisterPeerDelegates(peerKey);
			// SNS-закрытие по инициативе хоста НЕ порождает callback закрытия (локально
			// закрытое соединение даёт статус None, который OnStatusChanged игнорирует):
			// без явного уведомления кик/таймаут/отказ авторизации оставляли пира-призрака
			// в ростере. TCP чистится сам через read-loop -> OnPeerReadClosed; повторный
			// вызов безвреден — чистки идемпотентны
			int gonePeerKey = peerKey;
			MultiplayerState.RunOnMainThread(() =>
			{
				try
				{
					ModEntry.OnJoinPeerDisconnected(gonePeerKey);
				}
				catch (Exception exClose)
				{
					MpLog.Dbg($"NetSession.DisconnectPeer: ModEntry.OnJoinPeerDisconnected failed: {exClose.Message}");
				}
			});
		}
	}

	public static bool HasPeer(int peerKey)
	{
		if (peerKey == 0)
		{
			return PeerSenders.ContainsKey(0);
		}
		return PeerObjects.ContainsKey(peerKey);
	}

	public void StartHost(int port)
	{
		if (IsActive)
		{
			return;
		}
		TcpListener listener = null;
		int boundPort = 0;
		for (int i = 0; i <= 9; i++)
		{
			int candidatePort = port + i;
			try
			{
				var candidate = new TcpListener(IPAddress.Any, candidatePort);
				candidate.Start();
				listener = candidate;
				boundPort = candidatePort;
			}
			catch (SocketException)
			{
				if (i == 9)
				{
					throw;
				}
				continue;
			}
			break;
		}
		// цикл доходит сюда только через break (listener уже присвоен);
		// неудача на всех десяти портах уходит throw-ом из catch последней итерации
		if (boundPort != port)
		{
			MpLog.Info($"Host: default port {port} busy — using {boundPort} (copy #2 on this PC?)");
		}
		HostPort = boundPort;
		Listener = listener;
		IsHost = true;
		IsActive = true;
		var acceptThread = new Thread(AcceptLoop)
		{
			IsBackground = true,
			Name = "VTMP-Accept"
		};
		acceptThread.Start();
		MpLog.Info($"Host listener started on port {boundPort}");
		try
		{
			SteamSnsTransport.StartHostListener(this);
		}
		catch (Exception ex)
		{
			MpLog.Error($"SNS listener failed to start (TCP continues): {ex.Message}");
		}
	}

	internal void OnSnsHostPeerAccepted()
	{
		// отдельный гейт сессии не нужен (в отличие от TCP AcceptLoop под GenLock):
		// SNS-статус-колбэки доставляются только из Tick() -> RunCallbacks() на
		// главном потоке — в одном потоке со Stop, пересечь accept с остановкой нельзя
		IsConnected = true;
	}

	public void ConnectToHostViaSteam(ulong hostSteamId)
	{
		IsHost = false;
		SteamSnsTransport.ConnectOutbound(this, hostSteamId);
		IsActive = true;
		IsConnected = false;
		ClearLinkLostAtMost(SessionGeneration);
		// формат адреса строго "sns:<steamId>": BeginReconnect различает транспорт
		// только по этому префиксу — отображаемое имя хоста сюда передавать нельзя
		LastHostAddress = $"sns:{hostSteamId}";
		LastHostPort = 0;
		MpLog.Info($"Connecting to host via SNS: steamId {hostSteamId}");
	}

	internal void OnSnsOutboundConnected()
	{
		IsConnected = true;
		MpLog.Info("SNS outbound connected");
	}

	internal void OnSnsOutboundClosed(int generation)
	{
		if (generation == SessionGeneration)
		{
			bool isActive = IsActive;
			IsConnected = false;
			UnregisterPeerDelegates(0);
			Liveness.NoteGone(0);
			if (isActive)
			{
				RaiseLinkLost(generation);
			}
		}
	}

	public void StartClient(string host, int port, int timeoutMs = 3000, int expectedGeneration = -1)
	{
		var client = new TcpClient();
		var asyncResult = client.BeginConnect(host, port, null, null);
		if (!asyncResult.AsyncWaitHandle.WaitOne(timeoutMs))
		{
			try
			{
				client.Close();
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"NetSession.StartClient: tcpClient.Close failed: {exNet.Message}");
			}
			throw new SocketException(10060);
		}
		// WaitOne сработел, но соединение могли сбросить до EndConnect: закрываем
		// клиент ДО перевыброса (исключение уходит вызывающему, как из таймаут-ветки),
		// иначе сокет живёт до финализатора — тот же случай, что в ConnectTcp
		try
		{
			client.EndConnect(asyncResult);
		}
		catch (Exception exConnect)
		{
			MpLog.Dbg($"NetSession.StartClient: EndConnect failed: {exConnect.Message}");
			try
			{
				client.Close();
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"NetSession.StartClient: tcpClient.Close failed (#2): {exNet.Message}");
			}
			throw;
		}
		lock (GenLock)
		{
			if (expectedGeneration >= 0 && SessionGeneration != expectedGeneration)
			{
				MpLog.Info(
					$"StartClient: generation changed during connect ({expectedGeneration} -> "
						+ $"{SessionGeneration}), discarding local connection");
				try
				{
					client.Close();
					return;
				}
				catch (Exception swallowed)
				{
					MpLog.Swallowed("NetSession.StartClient", swallowed);
					return;
				}
			}
			AttachClientConnection(client, host, port, expectedGeneration >= 0 ? expectedGeneration : SessionGeneration);
		}
	}

	// bulk-каналы переживали остановку сессии: запись в словаре не удалялась, и быстрый
	// rejoin до прихода события закрытия от SNS пропускал поднятие bulk-канала —
	// вся передача сейва лезла в основной канал (head-of-line blocking)
	private static void CloseAllBulkChannels()
	{
		try
		{
			foreach (int bulkKey in BulkChannels.Keys)
			{
				CloseBulk(bulkKey);
			}
		}
		catch (Exception exBulk)
		{
			MpLog.Dbg($"NetSession.CloseAllBulkChannels failed: {exBulk.Message}");
		}
	}

	public void StopIfGeneration(int expectedGeneration)
	{
		// Проверка поколения РАНЬШЕ необратимых действий: CloseAllBulkChannels
		// закрывает SNS-соединения передачи сейва, и устаревший (stale) вызов
		// срывал bulk-каналы ЖИВОЙ новой сессии до того, как гейт успевал
		// сказать «stale, ignoring»
		TcpListener listener;
		List<Action> actions;
		lock (GenLock)
		{
			if (SessionGeneration != expectedGeneration)
			{
				MpLog.Dbg($"StopIfGeneration: stale {expectedGeneration} != {SessionGeneration}, ignoring");
				return;
			}
			IsActive = false;
			SessionGeneration++;
			listener = Listener;
			Listener = null;
			actions = new List<Action>(PeerClosers.Values);
			Liveness.Clear();
			PeerObjects.Clear();
			PeerSenders.Clear();
			PeerClosers.Clear();
			PeerDescs.Clear();
			PeerPollers.Clear();
			PeerSteamIds.Clear();
			// тот же случай, что в Stop(): гейт генерации уже не пропустит
			// per-peer чистку — чистим словари позиций целиком
			LatestPositionSeqPerPeer.Clear();
			LatestFullPositionSeqPerPeer.Clear();
			PositionPendingPerPeer.Clear();
			IsConnected = false;
			while (TryDequeueInbox(out _))
			{
			}
			while (StreamInbox.TryDequeue(out var discardedFrame))
			{
			}
			// и очереди стрима позиций/груза/курсоров — тот же случай, что в Stop():
			// гейт поколения стоит на входе (OnFrameReceived), уже стоящие в очереди
			// кадры его не проходят повторно и дожили бы до разбора следующей сессией
			byte[] discardedBinary;
			while (PositionBinInbox.TryDequeue(out discardedBinary))
			{
			}
			while (CargoBinInbox.TryDequeue(out discardedBinary))
			{
			}
			while (CursorBinInbox.TryDequeue(out var discardedCursor))
			{
			}
			while (PositionInbox.TryDequeue(out string discardedJson))
			{
			}
		}
		ResetInboundBudgets();
		try
		{
			listener?.Stop();
		}
		catch (Exception exNet)
		{
			MpLog.Dbg($"NetSession.StopIfGeneration: listener.Stop failed: {exNet.Message}");
		}
		foreach (var action in actions)
		{
			try
			{
				action();
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"NetSession.StopIfGeneration: item failed: {exNet.Message}");
			}
		}
			MpLog.Info($"StopIfGeneration: session {expectedGeneration} stopped atomically");
			// закрытие bulk-каналов — после гейта и вне GenLock (close-делегаты
			// трогают SNS-транспорт): только для ПОДТВЕРЖДЁННОГО поколения
			CloseAllBulkChannels();
	}

	private void AttachClientConnection(TcpClient client, string host, int port, int? expectedGeneration = null)
	{
		IsHost = false;
		int connectGeneration = expectedGeneration ?? SessionGeneration;
		TcpPeerConnection connection = null;
		connection = new TcpPeerConnection(client, 0, (kind, payload) =>
		{
			OnFrameReceived(0, connectGeneration, kind, payload);
		}, () =>
		{
			OnHostConnectionClosed(connectGeneration, connection);
		}, "VTMP-Read");
		RegisterPeerDelegates(0, connection, connection.Send, connection.Close, null, $"tcp-host:{host}", 0);
		IsActive = true;
		IsConnected = true;
		ClearLinkLostAtMost(SessionGeneration);
		LastHostAddress = host;
		LastHostPort = port;
		MpLog.Info($"Connected to host {host}:{port}");
		// потоки соединения (и колбэки _onFrame/_onClosed) стартуют только здесь, после
		// регистрации и публикации состояния: при мгновенном закрытии пира закрытие
		// приходит в уже полностью опубликованную сессию — с корректным RaiseLinkLost
		connection.Start();
	}

	private void OnHostConnectionClosed(int generation, object connectionToken)
	{
		if (generation != SessionGeneration)
		{
			MpLog.Dbg(
				$"ReadLoop (host-connection): stale generation {generation} != {SessionGeneration}, leaving new session state intact");
			return;
		}
		// проверка токена, снятие делегатов и LinkLost — АТОМАРНО под GenLock
		// (реконнект в той же сессии поколение не поднимает): в окне между ними
		// AdoptReconnectedTcp регистрировал НОВОЕ соединение, и старый ReadLoop
		// сносил его делегаты и поднимал LinkLost. RaiseLinkLost — тоже под локом:
		// AttachClientConnection снимает флаг (ClearLinkLostAtMost) под тем же
		// GenLock, и поднятие флага ПОСЛЕ снятия (ложная потеря хоста на уже
		// восстановленной сессии — лишний реконнект-цикл) невозможно
		lock (GenLock)
		{
			// ИДЕНТИЧНОСТЬ СОЕДИНЕНИЯ, не поколение — реконнект в той же
			// сессии не поднимает поколение, и старый ReadLoop мог снять НОВОЕ соединение.
			// Токен не бывает null: колбэк стартует из connection.Start() уже после
			// присвоения connection (потоки больше не запускаются из конструктора).
			if (PeerObjects.TryGetValue(0, out var registered) && !ReferenceEquals(registered, connectionToken))
			{
				MpLog.Dbg("ReadLoop (host-connection): stale CONNECTION token (reconnected), leaving new connection intact");
				return;
			}
			bool isActive = IsActive;
			IsConnected = false;
			UnregisterPeerDelegates(0);
			// NoteGone и RaiseLinkLost здесь, а не после лока: иначе они задевали
			// уже подменённое НОВОЕ соединение пира 0 (liveness-запись и LinkLost)
			Liveness.NoteGone(0);
			if (isActive)
			{
				RaiseLinkLost(generation);
			}
		}
	}

	// Клиент: восстановить соединение с последним хостом. Адрес "sns:<steamId>" — через Steam,
	// иначе TCP в фоновом потоке. onDone всегда вызывается на главном потоке.
	public void BeginReconnect(int timeoutMs, Action<bool> onDone)
	{
		if (IsConnected && PeerSenders.ContainsKey(0))
		{
			MultiplayerState.RunOnMainThread(() =>
			{
				onDone(obj: true);
			});
			return;
		}
		string host = LastHostAddress;
		int port = LastHostPort;
		if (!string.IsNullOrEmpty(host)
			&& host.StartsWith("sns:", StringComparison.Ordinal)
			&& ulong.TryParse(host.Substring(4), out var hostSteamId)
			&& hostSteamId != 0)
		{
			bool reconnected = ReconnectViaSteam(hostSteamId);
			MultiplayerState.RunOnMainThread(() =>
			{
				onDone(reconnected);
			});
			return;
		}
		if (string.IsNullOrEmpty(host) || port <= 0)
		{
			MultiplayerState.RunOnMainThread(() =>
			{
				onDone(obj: false);
			});
			return;
		}
		int generation = SessionGeneration;
		var reconnectThread = new Thread(() =>
		{
			var connected = ConnectTcp(host, port, timeoutMs);
			MultiplayerState.RunOnMainThread(() =>
			{
				AdoptReconnectedTcp(connected, generation, host, port, onDone);
			});
		})
		{
			IsBackground = true,
			Name = "VTMP-Reconnect"
		};
		reconnectThread.Start();
	}

	private bool ReconnectViaSteam(ulong hostSteamId)
	{
		try
		{
			// закрыть старый пир-0 и bulk ДО реконнекта: SNS не поднимает
			// close-callback при «тихой» смерти линка — старое соединение
			// висело зомби, а bulk оставался зарегистрированным (ContainsKey(0))
			// и новая передача уходила в мёртвый канал
			if (PeerClosers.TryGetValue(0, out var oldClose))
			{
				try
				{
					oldClose();
				}
				catch (Exception exClose)
				{
					MpLog.Dbg($"SNS reconnect: old peer-0 close: {exClose.Message}");
				}
			}
			CloseBulk(0);
			SteamSnsTransport.ConnectOutbound(this, hostSteamId);
			IsActive = true;
			ClearLinkLostAtMost(SessionGeneration);
			return true;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SNS reconnect failed: {ex.Message}");
			return false;
		}
	}

	// null = не удалось подключиться за timeoutMs.
	private static TcpClient ConnectTcp(string host, int port, int timeoutMs)
	{
		TcpClient client = null;
		try
		{
			client = new TcpClient();
			var asyncResult = client.BeginConnect(host, port, null, null);
			if (asyncResult.AsyncWaitHandle.WaitOne(timeoutMs))
			{
				client.EndConnect(asyncResult);
				return client;
			}
			try
			{
				client.Close();
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"NetSession.BeginReconnect: tcpClient.Close failed (#2): {exNet.Message}");
			}
			return null;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("NetSession.ConnectTcp", swallowed);
			try
			{
				client?.Close();
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"NetSession.BeginReconnect: tcpClient.Close failed: {exNet.Message}");
			}
			return null;
		}
	}

	// Главный поток: если сессия за время подключения сменилась — соединение закрыть;
	// иначе закрыть старое соединение с хостом и подставить новое.
	private void AdoptReconnectedTcp(TcpClient connected, int generation, string host, int port, Action<bool> onDone)
	{
		if (generation != SessionGeneration)
		{
			try
			{
				connected?.Close();
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"NetSession.BeginReconnect: connected.Close failed: {exNet.Message}");
			}
			onDone(obj: false);
			return;
		}
		if (connected != null)
		{
			try
			{
				if (PeerClosers.TryGetValue(0, out var closer))
				{
					closer();
				}
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"NetSession.BeginReconnect failed: {exNet.Message}");
			}
			// регистрация под GenLock: OnHostConnectionClosed сверяет токен и снимает
			// делегаты под тем же локом — без него старый ReadLoop сносил НОВУЮ
			// регистрацию в окне между проверкой токена и Unregister
			lock (GenLock)
			{
				AttachClientConnection(connected, host, port);
			}
		}
		onDone(connected != null);
	}

	public void Stop()
	{
		IsActive = false;
		_liveTestLag?.Dispose();
		_liveTestLag = null;
		List<Action> listClosers;
		lock (GenLock)
		{
			// мутация состояния строго под тем же локом, что и чтение в SendPeerItem:
			// без него воркер мог успеть взять делегат отправки у закрывающегося пира
			SessionGeneration++;
			Liveness.Clear();
			listClosers = new List<Action>(PeerClosers.Values);
			PeerObjects.Clear();
			PeerSenders.Clear();
			PeerClosers.Clear();
			PeerDescs.Clear();
			PeerPollers.Clear();
			PeerSteamIds.Clear();
			// per-peer словари позиций не чистятся через UnregisterPeerDelegates:
			// генерация уже поднята, последующие OnPeerReadClosed отсекаются гейтом,
			// а ключи пиров процесс-глобально монотонные — записи росли весь процесс
			LatestPositionSeqPerPeer.Clear();
			LatestFullPositionSeqPerPeer.Clear();
			PositionPendingPerPeer.Clear();
			IsConnected = false;
		}
		try
		{
			Listener?.Stop();
		}
		catch (Exception exNet)
		{
			MpLog.Dbg($"NetSession.Stop failed: {exNet.Message}");
		}
		try
		{
			SteamSnsTransport.Shutdown();
		}
		catch (Exception exNet)
		{
			MpLog.Dbg($"NetSession.Stop: SteamSnsTransport.Shutdown failed: {exNet.Message}");
		}
		try
		{
			SteamLobby.Shutdown();
		}
		catch (Exception exNet)
		{
			MpLog.Dbg($"NetSession.Stop: SteamLobby.Shutdown failed: {exNet.Message}");
		}
		try
		{
			StopOutbox();
		}
		catch (Exception exNet)
		{
			MpLog.Dbg($"NetSession.Stop: StopOutbox failed: {exNet.Message}");
		}
		foreach (var peerCloser in listClosers)
		{
			try
			{
				peerCloser?.Invoke();
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"NetSession.Stop: peerCloser.Invoke failed: {exNet.Message}");
			}
		}
		while (TryDequeueInbox(out _))
		{
		}
		CloseAllBulkChannels();
		while (StreamInbox.TryDequeue(out var discardedFrame))
		{
		}
		// очереди позиций/груза тоже переживали Stop: кадры прошлого мира доживали
		// до следующей сессии и применялись к новому миру (generation-гейт стоит на
		// входе, но уже стоящие в очереди кадры его проходили до этого фикс этапа)
		byte[] discardedBinary;
		while (PositionBinInbox.TryDequeue(out discardedBinary))
		{
		}
		while (CargoBinInbox.TryDequeue(out discardedBinary))
		{
		}
		while (CursorBinInbox.TryDequeue(out var discardedCursor))
		{
		}
		while (PositionInbox.TryDequeue(out string discardedJson))
		{
		}
		ResetInboundBudgets();
		ClearLinkLostAtMost(SessionGeneration);
		MpLog.Info("Session stopped");
	}

	private void AcceptLoop()
	{
		// Transient-сбой accept'а при живом слушателе (исчерпание дескрипторов и т.п.)
		// не должен убивать приём навсегда: раньше ЛЮБОЕ исключение делало break при живом
		// IsActive, и хост молча переставал принимать входящие. Как в AutoDiscovery.ListenLoop:
		// выходим только по остановке, между ретраями нарастающая пауза — backlog слушателя
		// держит входящие соединения. Останов отличаем по IsActive: Stop/StopIfGeneration
		// гасят флаг РАНЬШЕ остановки слушателя, поэтому исключение остановки приходит
		// уже при погашенном флаге
		int consecutiveFailures = 0;
		while (IsActive)
		{
			TcpClient client;
			try
			{
				client = Listener.AcceptTcpClient();
				consecutiveFailures = 0;
			}
			catch (Exception ex)
			{
				if (!IsActive)
				{
					MpLog.Dbg($"AcceptLoop exiting: {ex.Message}");
					break;
				}
				MpLog.Swallowed("NetSession.AcceptLoop: Listener.AcceptTcpClient", ex);
				consecutiveFailures++;
				Thread.Sleep(Math.Min(consecutiveFailures, 10) * 100);
				continue;
			}
			client.NoDelay = true;
		MpLog.Dbg($"Accepted incoming connection from {client.Client.RemoteEndPoint}");
			if (!TryAcceptPendingTcpConnection(client, out string remoteIp))
			{
			MpLog.Dbg($"AcceptLoop: too many pending TCP connections from {remoteIp ?? "?"} — closing");
				client.Close();
				continue;
			}
			int peerKey = MultiplayerState.AllocPeerKey();
			int acceptGeneration = SessionGeneration;
			var connection = new TcpPeerConnection(client, peerKey, (kind, payload) =>
			{
				OnFrameReceived(peerKey, acceptGeneration, kind, payload);
			}, () =>
			{
				OnPeerReadClosed(peerKey, acceptGeneration);
			}, "VTMP-Read");
			// accept блокировался: Stop() мог очистить карты пиров уже ПОСЛЕ нашей
			// проверки IsActive — соединение «воскресло» бы в новую сессию с её
			// генерацией. Сверяем под тем же локом, что мутирует Stop
			bool registered = false;
			lock (GenLock)
			{
				if (IsActive && acceptGeneration == SessionGeneration)
				{
					RegisterPeerDelegates(peerKey, connection, connection.Send, connection.Close, null,
						$"tcp-peer:{connection.RemoteDescription}", 0);
					registered = true;
				}
			}
			if (!registered)
			{
				MpLog.Info($"AcceptLoop: сессия закрыта во время accept — соединение отброшено (peer {peerKey})");
				try
				{
					connection.Close();
				}
				catch (Exception exNet)
				{
					MpLog.Dbg($"NetSession.AcceptLoop: tcpPeerConnection.Close failed: {exNet.Message}");
				}
				continue;
			}
			MpLog.Info($"Peer assigned key {peerKey}");
			IsConnected = true;
			// как в AttachClientConnection: потоки стартуют после регистрации —
			// _onClosed не может обогнать публикацию пира в сессии
			connection.Start();
		}
	}

	private const int MaxPendingTcpConnections = 16;

	private const int MaxPendingTcpConnectionsPerIp = 4;

	private static bool TryAcceptPendingTcpConnection(TcpClient client, out string remoteIp)
	{
		remoteIp = null;
		if (client.Client.RemoteEndPoint is IPEndPoint remote)
		{
			IPAddress address = remote.Address;
			if (address.IsIPv4MappedToIPv6)
			{
				address = address.MapToIPv4();
			}
			remoteIp = address.ToString();
		}
		return CanAcceptPendingTcpConnection(remoteIp);
	}

	// «Непринятое» TCP-соединение — ещё без записи HostPeerRegistry (Hello не начал вход).
	// Слот освобождается, когда пир становится известен, и закрывается при обрыве вместе с
	// PeerDescs; иначе один IP мог занять все дескрипторы/буферы до Hello.
	private static bool CanAcceptPendingTcpConnection(string remoteIp)
	{
		int total = 0;
		int sameIp = 0;
		foreach (var pair in PeerDescs)
		{
			string description = pair.Value;
			if (description == null || !description.StartsWith("tcp-peer:", StringComparison.Ordinal)
				|| HostPeerRegistry.Find(pair.Key) != null)
			{
				continue;
			}
			total++;
			string peerIp = TcpHostPart(description.Substring("tcp-peer:".Length));
			if (remoteIp != null && string.Equals(peerIp, remoteIp, StringComparison.OrdinalIgnoreCase))
			{
				sameIp++;
			}
		}
		return total < MaxPendingTcpConnections && sameIp < MaxPendingTcpConnectionsPerIp;
	}

	internal void OnPeerReadClosed(int peerKey, int generation)
	{
		if (generation != SessionGeneration)
		{
			MpLog.Dbg(
				$"ReadLoop (peer {peerKey}): stale generation {generation} != {SessionGeneration}, leaving new session state intact");
			return;
		}
		UnregisterPeerDelegates(peerKey);
		Liveness.NoteGone(peerKey);
		int gonePeerKey = peerKey;
		MultiplayerState.RunOnMainThread(() =>
		{
			try
			{
				ModEntry.OnJoinPeerDisconnected(gonePeerKey);
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"NetSession.OnPeerReadClosed: ModEntry.OnJoinPeerDisconnected failed: {exNet.Message}");
			}
		});
		if (PeerObjects.IsEmpty)
		{
			IsConnected = false;
		}
		MpLog.Info($"Peer disconnected. Remaining: {PeerObjects.Count}");
	}
}
