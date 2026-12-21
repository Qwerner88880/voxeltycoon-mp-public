using System;
using System.Runtime.InteropServices;
using System.Threading;
using Steamworks;

namespace VoxelTycoonMP.Net;

// Соединение с участником через Steam Networking Sockets.
public sealed class SteamPeerConnection : IPeerConnection
{
	private const int SendReliable = 8;

	// VT205-08: документированный предел одного сообщения SteamNetworkingSockets
	// (k_cbMaxSteamNetworkingSocketsMessageSizeSend = 512 КБ). Кадр больше лимита
	// SNS отвергает с k_EResultInvalidParam — раньше это рвало соединение всем
	// Steam-гостям. Превышение считаем ошибкой КАДРА (SnsFrameRejectedException).
	internal const int MaxSnsFrameBytes = 512 * 1024;

	internal static bool IsFrameTooLarge(int frameLength)
	{
		return frameLength > MaxSnsFrameBytes;
	}

	private readonly int _peerKey;

	private readonly Action<byte, byte[]> _onFrame;

	private readonly Action _onClosed;

	private int _closed;

	private int _closedNotified;

	// Буфер приёма переиспользуется между кадрами: Poll дёргается каждый кадр только
	// из SteamSnsTransport.Tick (главный поток, соединения опрашиваются последовательно),
	// поэтому поле не требует синхронизации и не мусорит GC в покадровом пути.
	private readonly IntPtr[] _pollBuffer = new IntPtr[16];

	/// <summary>Транспортный RTT от Steam Networking (без прикладной очереди —
	/// в отличие от прикладного пинга). false — статус недоступен.</summary>
	public bool TryGetRttMs(out int rttMs)
	{
		rttMs = 0;
		try
		{
			SteamNetConnectionRealTimeStatus_t status = default;
			SteamNetConnectionRealTimeLaneStatus_t lane = default;
			if (SteamNetworkingSockets.GetConnectionRealTimeStatus(Handle, ref status, 0, ref lane) == EResult.k_EResultOK)
			{
				rttMs = status.m_nPing;
				return true;
			}
		}
		catch (Exception exNet)
		{
			MpLog.Dbg($"SteamPeerConnection.TryGetRttMs failed: {exNet.Message}");
		}
		return false;
	}

	public string RemoteDescription { get; }

	/// <summary>Пинг по Steam-метрике соединения (m_nPing), обновляется самим SNS.
	/// -1 — статус недоступен.</summary>
	internal int QuickPingMs()
	{
		return TryGetRttMs(out int rttMs) ? rttMs : -1;
	}

	internal HSteamNetConnection Handle { get; private set; }

	internal SteamPeerConnection(HSteamNetConnection handle, ulong remoteSteamId,
		int peerKey, Action<byte, byte[]> onFrame, Action onClosed)
	{
		Handle = handle;
		_peerKey = peerKey;
		_onFrame = onFrame;
		_onClosed = onClosed;
		RemoteDescription = $"sns:{remoteSteamId}";
	}

	public unsafe void Send(byte kind, byte[] payload)
	{
		if (Volatile.Read(ref _closed) == 1)
		{
			throw new InvalidOperationException("connection closed");
		}
		byte[] frame = new byte[1 + payload.Length];
		frame[0] = kind;
		Buffer.BlockCopy(payload, 0, frame, 1, payload.Length);
		if (IsFrameTooLarge(frame.Length))
		{
			throw new SnsFrameRejectedException($"SNS frame too large (peer {_peerKey}, {frame.Length}B > {MaxSnsFrameBytes}B)");
		}
		fixed (byte* ptr = frame)
		{
			var sendResult = SteamNetworkingSockets.SendMessageToConnection(Handle,
				(IntPtr)ptr, (uint)frame.Length, SendReliable, out long messageNumber);
			if (sendResult is EResult.k_EResultOK or EResult.k_EResultIgnored)
			{
				return;
			}
			if (sendResult == EResult.k_EResultLimitExceeded)
			{
				throw new SnsSendLimitException($"send queue limit exceeded (peer {_peerKey})");
			}
			// k_EResultInvalidParam (например, размер) — отвергнут сам кадр, не канал.
			if (sendResult == EResult.k_EResultInvalidParam)
			{
				throw new SnsFrameRejectedException($"SNS rejected frame (peer {_peerKey}, {frame.Length}B): {sendResult}");
			}
			throw new InvalidOperationException($"SNS send to peer {_peerKey} -> {sendResult}");
		}
	}

	public void Close()
	{
		if (Interlocked.Exchange(ref _closed, 1) == 1)
		{
			return;
		}
		try
		{
			SteamNetworkingSockets.CloseConnection(Handle, 0, "closed", false);
		}
		catch (Exception exNet)
		{
			MpLog.Dbg($"SteamPeerConnection.Close: SteamNetworkingSockets.CloseConnection failed: {exNet.Message}");
		}
	}

	internal void NotifyClosed()
	{
		if (Interlocked.Exchange(ref _closedNotified, 1) == 1)
		{
			return;
		}
		Close();
		try
		{
			_onClosed();
		}
		catch (Exception exNet)
		{
			MpLog.Dbg($"SteamPeerConnection.NotifyClosed: _onClosed failed: {exNet.Message}");
		}
	}

	internal unsafe void Poll()
	{
		if (Volatile.Read(ref _closed) == 1)
		{
			return;
		}
		int received;
		try
		{
			received = SteamNetworkingSockets.ReceiveMessagesOnConnection(Handle, _pollBuffer, _pollBuffer.Length);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SNS poll peer {_peerKey} failed: {ex.Message}");
			return;
		}
		bool guestFrameLimitExceeded = false;
		for (int i = 0; i < received; i++)
		{
			var message = SteamNetworkingMessage_t.FromIntPtr(_pollBuffer[i]);
			try
			{
				if (_peerKey != 0 && message.m_cbSize > 1L + NetSession.InboundGuestFrameMaxBytes)
				{
					guestFrameLimitExceeded = true;
				}
				else if (message.m_pData != IntPtr.Zero
					&& message.m_cbSize >= 1) /* >=1: кадр только с kind, пустой payload — TCP его доставляет, SNS ронял */
				{
					byte arg = *(byte*)(void*)message.m_pData;
					byte[] payload = new byte[message.m_cbSize - 1];
					Marshal.Copy((IntPtr)((byte*)(void*)message.m_pData + 1), payload, 0, payload.Length);
					try
					{
						_onFrame(arg, payload);
					}
					catch (Exception ex)
					{
						MpLog.Error($"SNS frame handler failed (peer {_peerKey}): {ex.Message}");
					}
				}
			}
			finally
			{
				SteamNetworkingMessage_t.Release(_pollBuffer[i]);
			}
		}
		if (guestFrameLimitExceeded)
		{
			MpLog.Info($"SNS poll peer {_peerKey}: guest frame above {NetSession.InboundGuestFrameMaxBytes}B — closing");
			NotifyClosed();
		}
	}
}
