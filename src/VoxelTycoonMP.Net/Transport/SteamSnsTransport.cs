using System;
using System.Collections.Generic;
using Steamworks;
using VoxelTycoon;
using VoxelTycoon.Integrations.Steam;

namespace VoxelTycoonMP.Net;

// Транспорт Steam: слушающий сокет хоста, исходящее подключение клиента, отдельный канал для передачи сейва, обработка смены статуса
// соединений.
public static class SteamSnsTransport
{
	private static readonly string KeyGate = "VTMP.SNS.Gate";

	private static readonly string KeyStatusCallback = "VTMP.SNS.StatusCallback";

	private static readonly string KeyListenSocket = "VTMP.SNS.ListenSocket";

	// хендл ИСХОДЯЩЕГО соединения клиент→хост: «connected»-статус приходит и для
	// принятых на хосте пиров (FindByHandle ищет по всем PeerObjects), а
	// OnSnsOutboundConnected — только про outbound
	private static readonly string KeyOutboundHandle = "VTMP.SNS.OutboundHandle";

	// Буфер отправки bulk-соединения (порт 1): по умолчанию у Steam 512 КБ — чанк сейва 500 КБ
	// он не берёт, пока предыдущий почти не ушёл, и конвейер «Steam шлёт, а следующий уже лежит
	// в буфере» не складывался (сейв шёл 126 КБ/с при SendRate 4 МБ/с). 32 МБ вмещают несколько
	// чанков. Только у bulk: на главном канале такой буфер копил бы мегабайты перед
	// контрольными кадрами (пинги, подтверждения), и при медленной связи они ждали бы секундами.
	private const int BulkSendBufferBytes = 32 * 1024 * 1024;

	private static object Gate => NetSession.GetShared(KeyGate, () => new object());

	private static Callback<SteamNetConnectionStatusChangedCallback_t> StatusCallbackSlot
	{
		get => SharedState.Raw(KeyStatusCallback) as Callback<SteamNetConnectionStatusChangedCallback_t>;
		set => SharedState.Set(KeyStatusCallback, value);
	}

	private static HSteamListenSocket BulkListenSocketSlot
	{
		get
		{
			object data = SharedState.Raw("VTMP.SNS.BulkListenSocket");
			if (data is HSteamListenSocket)
			{
				return (HSteamListenSocket)data;
			}
			return default;
		}
		set => SharedState.Set("VTMP.SNS.BulkListenSocket", value);
	}

	private static HSteamListenSocket ListenSocketSlot
	{
		get
		{
			object data = SharedState.Raw(KeyListenSocket);
			if (data is HSteamListenSocket)
			{
				return (HSteamListenSocket)data;
			}
			return default;
		}
		set => SharedState.Set(KeyListenSocket, value);
	}

	private static HSteamNetConnection OutboundHandleSlot
	{
		get
		{
			object data = SharedState.Raw(KeyOutboundHandle);
			return data is HSteamNetConnection handle ? handle : default;
		}
		set => SharedState.Set(KeyOutboundHandle, value);
	}

	public static bool SteamAvailable
	{
		get
		{
			try
			{
				var steamManager = Manager<SteamManager>.Current;
				return steamManager != null && steamManager.Initialized;
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("SteamSnsTransport.SteamAvailable", swallowed);
				return false;
			}
		}
	}

	public static void StartHostListener(NetSession session)
	{
		lock (Gate)
		{
			if (!SteamAvailable)
			{
				MpLog.Info("SNS transport: Steam not available — TCP only");
				return;
			}
			EnsureCore(session);
			try
			{
				SteamNetworkingUtils.InitRelayNetworkAccess();
				ApplySnsThroughputConfig();
				ListenSocketSlot = SteamNetworkingSockets.CreateListenSocketP2P(0, 0, new SteamNetworkingConfigValue_t[0]);
				MpLog.Info($"SNS listener started (P2P virtual port 0), handle {ListenSocketSlot.m_HSteamListenSocket}");
				try
				{
					// отдельный bulk-слушатель (порт 1): передача сейвов не встаёт
					// в очередь главного канала; принятые соединения наследуют его настройки
					// (большой буфер отправки — на хосте, который и шлёт сейв)
					var bulkOptions = BulkConnectionOptions();
					BulkListenSocketSlot = SteamNetworkingSockets.CreateListenSocketP2P(1, bulkOptions.Length, bulkOptions);
					MpLog.Info($"SNS bulk listener started (P2P virtual port 1), handle {BulkListenSocketSlot.m_HSteamListenSocket}");
				}
				catch (Exception exBulk)
				{
					MpLog.Dbg($"SNS bulk listener failed (chunks пойдут по главному каналу): {exBulk.Message}");
				}
			}
			catch (Exception ex)
			{
				MpLog.Error($"SNS CreateListenSocketP2P failed: {ex.Message}");
			}
		}
	}

	private unsafe static void ApplySnsThroughputConfig()
	{
		try
		{
			// SendRateMin = 1MB/s: Steam стартует с этого значения. Раньше 256KB/s =
			// фактический потолок на коротких передачах (сейв кончался до разгона)
			// 4MB/s floor: Steam's congestion controller стартует с SendRateMin.
			// При 1MB/s мы упирались ровно в 1MB/s (985 KB/s фактически). Растём до 4MB/s.
			int sendRateMin = 4194304;
			int sendRateMax = 16777216;
			// буфер отправки здесь НЕ трогаем: глобальный большой буфер достался бы и главному
			// каналу — 32 МБ получают только bulk-соединения (BulkConnectionOptions)
			try
			{
				SteamNetworkingUtils.SetConfigValue(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMin,
					ESteamNetworkingConfigScope.k_ESteamNetworkingConfig_Global, IntPtr.Zero,
					ESteamNetworkingConfigDataType.k_ESteamNetworkingConfig_Int32, new IntPtr(&sendRateMin));
			}
			catch (Exception exNet)
			{
				// SendRateMin не применился: Steam возьмёт дефолт, соединение работает
				MpLog.Swallowed("SteamSnsTransport.ApplySnsThroughputConfig: SendRateMin", exNet);
			}
			try
			{
				SteamNetworkingUtils.SetConfigValue(ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendRateMax,
					ESteamNetworkingConfigScope.k_ESteamNetworkingConfig_Global, IntPtr.Zero,
					ESteamNetworkingConfigDataType.k_ESteamNetworkingConfig_Int32, new IntPtr(&sendRateMax));
			}
			catch (Exception exNet)
			{
				// SendRateMax не применился: скорость останется дефолтной, соединение работает
				MpLog.Swallowed("SteamSnsTransport.ApplySnsThroughputConfig: SendRateMax", exNet);
			}
			MpLog.Dbg("SNS throughput config applied (sendRate 4MB/s..16MB/s)");
		}
		catch (Exception ex)
		{
			// настройка скорости не применилась целиком: дефолты Steam, соединение работает
			MpLog.Swallowed("SteamSnsTransport.ApplySnsThroughputConfig", ex);
		}
	}

	public static SteamPeerConnection ConnectOutbound(NetSession session, ulong hostSteamId)
	{
		lock (Gate)
		{
			if (!SteamAvailable)
			{
				throw new InvalidOperationException("Steam not available");
			}
			EnsureCore(session);
			try
			{
				SteamNetworkingUtils.InitRelayNetworkAccess();
				ApplySnsThroughputConfig();
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"SteamSnsTransport.ConnectOutbound failed: {exNet.Message}");
			}
			SteamNetworkingIdentity hostIdentity = default;
			hostIdentity.SetSteamID64(hostSteamId);
			var handle = SteamNetworkingSockets.ConnectP2P(ref hostIdentity, 0, 0,
				new SteamNetworkingConfigValue_t[0]);
			if (handle.m_HSteamNetConnection == HSteamNetConnection.Invalid.m_HSteamNetConnection)
			{
				throw new InvalidOperationException("ConnectP2P invalid handle");
			}
			// до первого Tick: Connected-статус этого хендла придет не раньше следующего
			// RunCallbacks, слот уже должен указывать на актуальный outbound
			OutboundHandleSlot = handle;
			int generation = NetSession.CurrentGeneration;
			var connection = new SteamPeerConnection(handle, hostSteamId, 0, (kind, payload) =>
			{
				session.OnFrameReceived(0, generation, kind, payload);
			}, () =>
			{
				session.OnSnsOutboundClosed(generation);
			});
			NetSession.RegisterPeerDelegates(0, connection, connection.Send, connection.Close,
				connection.Poll, $"sns-host:{hostSteamId}", hostSteamId);
			MpLog.Info($"SNS outbound to {hostSteamId} handle {handle.m_HSteamNetConnection}");
			return connection;
		}
	}

	/// <summary>Клиент: открыть bulk-канал к хосту (P2P порт 1) для чанков сейва.
	/// Идемпотентно; при недоступности чанки придут по главному каналу (fallback).</summary>
	public static void ConnectBulk(NetSession session)
	{
		if (!SteamAvailable || session == null || !session.IsActive)
		{
			return;
		}
		ulong hostSteamId = NetSession.PeerSteamIdOf(0);
		if (hostSteamId == 0)
		{
			// в плейтесте 29.09 канал не поднялся БЕЗ единой строки в логах — теперь
			// причина видна (без id хоста P2P-порт 1 не подключить)
			MpLog.Info("SNS bulk connect skipped: host steam id unknown — чанки пойдут по главному каналу");
			return;
		}
		if (NetSession.BulkChannels.ContainsKey(0))
		{
			return;
		}
		try
		{
			SteamNetworkingIdentity hostIdentity = default;
			hostIdentity.SetSteamID64(hostSteamId);
			var bulkOptions = BulkConnectionOptions();
			var handle = SteamNetworkingSockets.ConnectP2P(ref hostIdentity, 1, bulkOptions.Length, bulkOptions);
			if (handle.m_HSteamNetConnection == HSteamNetConnection.Invalid.m_HSteamNetConnection)
			{
				MpLog.Info("SNS bulk connect: invalid handle — чанки по главному каналу");
				return;
			}
			int generation = NetSession.CurrentGeneration;
			var bulkConnection = new SteamPeerConnection(handle, hostSteamId, 0, (kind, payload) =>
			{
				if (kind == NetSession.FrameKindSaveChunk)
				{
					session.OnFrameReceived(0, generation, kind, payload);
				}
			}, () =>
			{
				NetSession.BulkChannels.TryRemove(0, out var _);
			});
			NetSession.BulkChannels[0] = new object[] { bulkConnection.Send, bulkConnection.Poll, bulkConnection.Close, bulkConnection };
			MpLog.Info($"SNS bulk channel to host opened (port 1), handle {handle.m_HSteamNetConnection}");
		}
		catch (Exception ex)
		{
			MpLog.Info($"SNS bulk connect failed: {ex.Message} — чанки по главному каналу");
		}
	}

	// Настройки bulk-соединения при создании: слушатель хоста (их наследуют принятые
	// соединения) и исходящее подключение клиента. Главный канал остаётся с буфером Steam по умолчанию.
	private static SteamNetworkingConfigValue_t[] BulkConnectionOptions()
	{
		return new[]
		{
			new SteamNetworkingConfigValue_t
			{
				m_eValue = ESteamNetworkingConfigValue.k_ESteamNetworkingConfig_SendBufferSize,
				m_eDataType = ESteamNetworkingConfigDataType.k_ESteamNetworkingConfig_Int32,
				m_val = new SteamNetworkingConfigValue_t.OptionValue { m_int32 = BulkSendBufferBytes }
			}
		};
	}

	public static void Shutdown()
	{
		lock (Gate)
		{
			try
			{
				StatusCallbackSlot?.Dispose();
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"SteamSnsTransport.Shutdown: StatusCallbackSlot.Dispose failed: {exNet.Message}");
			}
			StatusCallbackSlot = null;
			try
			{
				var bulkListenSocketSlot = BulkListenSocketSlot;
				if (bulkListenSocketSlot.m_HSteamListenSocket != HSteamListenSocket.Invalid.m_HSteamListenSocket)
				{
					SteamNetworkingSockets.CloseListenSocket(bulkListenSocketSlot);
				}
			}
			catch (Exception exBulk)
			{
				MpLog.Dbg($"SteamSnsTransport.Shutdown failed: {exBulk.Message}");
			}
			BulkListenSocketSlot = default;
			var listenSocketSlot = ListenSocketSlot;
			if (listenSocketSlot.m_HSteamListenSocket != HSteamListenSocket.Invalid.m_HSteamListenSocket)
			{
				try
				{
					SteamNetworkingSockets.CloseListenSocket(listenSocketSlot);
				}
				catch (Exception exNet)
				{
					MpLog.Dbg($"SteamSnsTransport.Shutdown: SteamNetworkingSockets.CloseListenSocket failed: {exNet.Message}");
				}
			}
			ListenSocketSlot = default;
			// хендл прошлой сессии не должен доживать до следующего host-режима: значения
			// хендлов SNS переиспользуются, и «Connected» принятого пира мог совпасть
			// со старым outbound-хендлом (ложный OnSnsOutboundConnected на хосте)
			OutboundHandleSlot = default;
			MpLog.Info("SNS transport stopped");
		}
	}

	private static void EnsureCore(NetSession session)
	{
		// колбэк привязываем к ПОСЛЕДНЕЙ сессии, поднявшей транспорт: прошлая могла уйти
		// без Shutdown (StopIfGeneration отменённого джойна его не зовёт), и её объект
		// продолжал бы получать статус-события вместо новой сессии. Dispose чужого колбэка
		// безопасен и между копиями сборки: Callback<T> — тип Steamworks.NET, общий для всех
		try
		{
			StatusCallbackSlot?.Dispose();
		}
		catch (Exception exNet)
		{
			MpLog.Dbg($"SteamSnsTransport.EnsureCore: StatusCallbackSlot.Dispose failed: {exNet.Message}");
		}
		StatusCallbackSlot = Callback<SteamNetConnectionStatusChangedCallback_t>.Create(status =>
			{
				OnStatusChanged(session, status);
			});
	}

	public static void Tick()
	{
		if (StatusCallbackSlot == null)
		{
			return;
		}
		try
		{
			SteamNetworkingSockets.RunCallbacks();
			foreach (var peerPoller in NetSession.PeerPollers)
			{
				try
				{
					peerPoller.Value?.Invoke();
				}
				catch (Exception exNet)
				{
					MpLog.Dbg($"SteamSnsTransport.Tick: Value.Invoke failed: {exNet.Message}");
				}
			}
			foreach (var bulkChannel in NetSession.BulkChannels)
			{
				try
				{
					((Action)bulkChannel.Value[NetSession.BulkPoll])?.Invoke();
				}
				catch (Exception exBulk)
				{
					MpLog.Dbg($"SNS bulk poll: {exBulk.Message}");
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SNS tick: {ex.Message}");
		}
	}

	/// <summary>RTT соединения по метрике САМОГО SNS-транспорта: Steam непрерывно
	/// меряет пинг на уровне протокола — мимо наших очередей и игровых потоков.
	/// Не зависит ни от передав сейвов, ни от фризов кадров. -1 = недоступно.</summary>
	internal static int TransportPingMs(object peerToken)
	{
		try
		{
			if (peerToken is SteamPeerConnection connection)
			{
				return connection.QuickPingMs();
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("SteamSnsTransport.TransportPingMs", swallowed);
		}
		return -1;
	}

	/// <summary>Строка телеметрии соединения пира для передачи сейва (раз в секунду + финал):
	/// пинг, оценка скорости congestion-контроллера Steam, фактический поток в обе стороны,
	/// очередь к отправке и неподтверждённое. bulk=false — главный канал пира.</summary>
	internal static string DescribeLink(int peerKey, bool bulk)
	{
		try
		{
			var handle = ConnectionHandleOf(peerKey, bulk);
			if (handle == null)
			{
				return "tcp";
			}
			SteamNetConnectionRealTimeStatus_t status = default;
			SteamNetConnectionRealTimeLaneStatus_t lane = default;
			if (SteamNetworkingSockets.GetConnectionRealTimeStatus(handle.Value, ref status, 0, ref lane) == EResult.k_EResultOK)
			{
				return $"ping={status.m_nPing}ms rate={status.m_nSendRateBytesPerSecond / 1024}KB/s "
					+ $"in={status.m_flInBytesPerSec / 1024:F0}KB/s out={status.m_flOutBytesPerSec / 1024:F0}KB/s "
					+ $"pendingRel={status.m_cbPendingReliable / 1024}KB unackedRel={status.m_cbSentUnackedReliable / 1024}KB "
					+ $"queue={(long)status.m_usecQueueTime / 1000}ms qualityLocal={status.m_flConnectionQualityLocal:F2}";
			}
			return "status-unavailable";
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("SteamSnsTransport.DescribeLink", swallowed);
			return "?";
		}
	}

	/// <summary>Подробный отчёт Steam о главном соединении пира — раз на передачу:
	/// по нему видно, идёт ли связь через ретранслятор Steam (для решения о ICE).
	/// Многострочный отчёт сжимается в одну строку лога.</summary>
	internal static string DescribeDetailedLink(int peerKey)
	{
		try
		{
			var handle = ConnectionHandleOf(peerKey, bulk: false);
			if (handle == null)
			{
				return "tcp";
			}
			int written = SteamNetworkingSockets.GetDetailedConnectionStatus(handle.Value, out string report, 4096);
			if (written == -1 || string.IsNullOrEmpty(report))
			{
				return "unavailable";
			}
			return string.Join(" | ", report.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("SteamSnsTransport.DescribeDetailedLink", swallowed);
			return "?";
		}
	}

	private static HSteamNetConnection? ConnectionHandleOf(int peerKey, bool bulk)
	{
		if (bulk && NetSession.BulkChannels.TryGetValue(peerKey, out var channel)
			&& channel.Length > NetSession.BulkConnection
			&& HandleOf(channel[NetSession.BulkConnection]) is HSteamNetConnection bulkHandle)
		{
			return bulkHandle;
		}
		if (NetSession.PeerObjects.TryGetValue(peerKey, out var peerObject))
		{
			return HandleOf(peerObject);
		}
		return null;
	}

	// Соединение в общем слоте могла создать другая копия сборки мода: тогда
	// «is SteamPeerConnection» ложно, и телеметрия писала бы «tcp» про Steam-соединение.
	// Handle такой копии читаем по имени — HSteamNetConnection из Steamworks.NET у всех копий один.
	private static HSteamNetConnection? HandleOf(object connection)
	{
		if (connection is SteamPeerConnection own)
		{
			return own.Handle;
		}
		if (connection == null || connection.GetType().Name != nameof(SteamPeerConnection))
		{
			return null;
		}
		var handleProperty = connection.GetType().GetProperty(nameof(SteamPeerConnection.Handle),
			System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
		return handleProperty?.GetValue(connection, null) is HSteamNetConnection foreign ? foreign : null;
	}

	// Обратный вызов Steam на смену состояния соединения: входящее (Connecting) — принять как
	// bulk-канал или как нового пира; Connected — исходящее установлено; закрытие — уведомить
	// пира и убрать его bulk-каналы.
	private unsafe static void OnStatusChanged(NetSession session, SteamNetConnectionStatusChangedCallback_t status)
	{
		try
		{
			var connection = FindByHandle(status.m_hConn);
			switch (status.m_info.m_eState)
			{
				case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting:
					if (!TryAcceptBulk(session, status))
					{
						AcceptPeer(session, status, connection);
					}
					break;
				case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected:
					// только ИСХОДЯЩЕЕ соединение клиент→хост: connection найден по всем
					// PeerObjects, включая host-side принятых пиров — для них вызов
					// ставил ложный флаг и писал «SNS outbound connected» на каждый джоин
					if (connection != null && OutboundHandleSlot.m_HSteamNetConnection == status.m_hConn.m_HSteamNetConnection)
					{
						session.OnSnsOutboundConnected();
					}
					break;
				case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer:
				case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ProblemDetectedLocally:
					connection?.NotifyClosed();
					CloseBulkChannelsOf(status.m_hConn);
					break;
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SNS status handler failed: {ex.Message}");
		}
	}

	// bulk-входящие (порт 1): маршрутизация мимо главного пира.
	// true = соединение пришло на bulk-сокет и здесь обработано (принято или закрыто).
	private unsafe static bool TryAcceptBulk(NetSession session, SteamNetConnectionStatusChangedCallback_t status)
	{
		var bulkSlot = BulkListenSocketSlot;
		if (bulkSlot.m_HSteamListenSocket == HSteamListenSocket.Invalid.m_HSteamListenSocket
			|| status.m_info.m_hListenSocket.m_HSteamListenSocket != bulkSlot.m_HSteamListenSocket)
		{
			return false;
		}
		// дальше соединение точно на bulk-сокете: false возвращать уже нельзя — OnStatusChanged
		// пошёл бы в AcceptPeer с этим же хендлом, а повторный AcceptConnection принятого
		// соединения не пройдёт, и оно останется без поллера и закрытия
		try
		{
			ulong bulkSteamId = status.m_info.m_identityRemote.GetSteamID64();
			int bulkPeerKey = NetSession.PeerKeyOfSteamId(bulkSteamId);
			if (bulkPeerKey == 0)
			{
				MpLog.Info($"SNS bulk accept: peer {bulkSteamId} без главного соединения — отклоняю");
				try
				{
					SteamNetworkingSockets.CloseConnection(status.m_hConn, 0, "no-main-peer", true);
				}
				catch (Exception swallowed)
				{
					MpLog.Swallowed("SteamSnsTransport.OnStatusChanged: SteamNetworkingSockets.CloseConnection", swallowed);
				}
				return true;
			}
			if (SteamNetworkingSockets.AcceptConnection(status.m_hConn) == EResult.k_EResultOK)
			{
				int bulkGeneration = NetSession.CurrentGeneration;
				int capturedKey = bulkPeerKey;
				var bulkPeer = new SteamPeerConnection(status.m_hConn, bulkSteamId, capturedKey, (kind, payload) =>
				{
					if (kind == NetSession.FrameKindSaveChunk)
					{
						session.OnFrameReceived(capturedKey, bulkGeneration, kind, payload);
					}
				}, () =>
				{
					NetSession.BulkChannels.TryRemove(capturedKey, out var _);
				});
				NetSession.BulkChannels[capturedKey] = new object[] { bulkPeer.Send, bulkPeer.Poll, bulkPeer.Close, bulkPeer };
				MpLog.Info($"SNS bulk channel accepted from peer {capturedKey} (steam {bulkSteamId})");
			}
			return true;
		}
		catch (Exception exBulkAccept)
		{
			MpLog.Info($"SNS bulk accept failed: {exBulkAccept.Message}");
			// исключение могло случиться уже после успешного AcceptConnection — гасим соединение:
			// принятое, но не зарегистрированное, провисло бы без поллера и закрытия до разрыва пиром
			try
			{
				SteamNetworkingSockets.CloseConnection(status.m_hConn, 0, "bulk-accept-failed", true);
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("SteamSnsTransport.TryAcceptBulk: SteamNetworkingSockets.CloseConnection", swallowed);
			}
			return true;
		}
	}

	// Хост: входящее соединение на главный сокет — новый пир.
	private unsafe static void AcceptPeer(NetSession session, SteamNetConnectionStatusChangedCallback_t status, SteamPeerConnection known)
	{
		var listenSocketSlot = ListenSocketSlot;
		if (known != null || listenSocketSlot.m_HSteamListenSocket == HSteamListenSocket.Invalid.m_HSteamListenSocket)
		{
			return;
		}
		var acceptResult = SteamNetworkingSockets.AcceptConnection(status.m_hConn);
		if (acceptResult != EResult.k_EResultOK)
		{
			MpLog.Dbg($"SNS AcceptConnection -> {acceptResult}");
			return;
		}
		int peerKey = MultiplayerState.AllocPeerKey();
		int generation = NetSession.CurrentGeneration;
		ulong steamID = status.m_info.m_identityRemote.GetSteamID64();
		var sessionRef = session;
		var accepted = new SteamPeerConnection(status.m_hConn, steamID, peerKey, (kind, payload) =>
		{
			sessionRef.OnFrameReceived(peerKey, generation, kind, payload);
		}, () =>
		{
			sessionRef.OnPeerReadClosed(peerKey, generation);
		});
		NetSession.RegisterPeerDelegates(peerKey, accepted, accepted.Send, accepted.Close, accepted.Poll, $"sns-peer:{steamID}", steamID);
		sessionRef.OnSnsHostPeerAccepted();
		MpLog.Info($"SNS peer accepted: key {peerKey} steamId {steamID}");
	}

	// bulk-соединения не в PeerObjects — чистим по хендлу отдельно
	private static void CloseBulkChannelsOf(HSteamNetConnection connection)
	{
		try
		{
			List<int> bulkDead = null;
			foreach (var bulkChannel in NetSession.BulkChannels)
			{
				if (bulkChannel.Value.Length > NetSession.BulkConnection
					&& bulkChannel.Value[NetSession.BulkConnection] is SteamPeerConnection bulkConn
					&& bulkConn.Handle.m_HSteamNetConnection == connection.m_HSteamNetConnection)
				{
					(bulkDead ??= new List<int>()).Add(bulkChannel.Key);
				}
			}
			if (bulkDead != null)
			{
				for (int i = 0; i < bulkDead.Count; i++)
				{
					NetSession.CloseBulk(bulkDead[i]);
				}
			}
		}
		catch (Exception exBulkDead)
		{
			MpLog.Dbg($"SNS bulk close cleanup: {exBulkDead.Message}");
		}
	}

	private static SteamPeerConnection FindByHandle(HSteamNetConnection handle)
	{
		foreach (var peerObject in NetSession.PeerObjects)
		{
			if (peerObject.Value is SteamPeerConnection connection
				&& connection.Handle.m_HSteamNetConnection == handle.m_HSteamNetConnection)
			{
				return connection;
			}
		}
		return null;
	}
}
