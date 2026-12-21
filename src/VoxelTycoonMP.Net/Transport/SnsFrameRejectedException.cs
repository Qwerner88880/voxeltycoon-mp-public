using System;

namespace VoxelTycoonMP.Net;

// VT205-08: SteamNetworkingSockets отверг КОНКРЕТНЫЙ кадр (k_EResultInvalidParam —
// например, больше лимита сообщения 512 КБ). Соединение при этом живо: outbox
// дропает кадр и НЕ вызывает DisconnectPeer.
public sealed class SnsFrameRejectedException : Exception
{
	public SnsFrameRejectedException(string message)
		: base(message)
	{
	}
}
