using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace VoxelTycoonMP.Net;

// Бинарный канал курсоров (kind 7): 13-байтные пакеты CursorPacket в обе стороны.
public partial class NetSession
{
	public static ConcurrentQueue<KeyValuePair<int, byte[]>> CursorBinInbox =>
		GetShared("VTMP.CursorBinInbox", () => new ConcurrentQueue<KeyValuePair<int, byte[]>>());

	/// <summary>Клиент → хост. Низкий приоритет: потерянный/устаревший курсор не должен
	/// задвигать контрольные кадры.</summary>
	public void SendCursorToHost(byte[] payload)
	{
		if (payload == null || !PeerSenders.ContainsKey(0))
		{
			return;
		}
		try
		{
			SendReliableWithRetry(0, FrameKindCursorBin, payload, blocking: false, "Cursor", -1, priority: false, 0);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("NetSession.SendCursorToHost", swallowed);
		}
	}

	/// <summary>Хост → конкретный пир. Пирам, ещё качающим сейв, курсоры не шлём (им они не нужны
	/// и только раздували бы бэклог входа).</summary>
	public void SendCursorToPeer(int peerKey, byte[] payload)
	{
		if (payload == null)
		{
			return;
		}
		try
		{
			// Состояние сессии получает только допущенное соединение (после Hello):
			// подключившемуся без Hello уходили курсоры гостей
			if (!ReceivesBroadcasts(peerKey))
			{
				return;
			}
			// Горячий путь (релей до 15 Гц на игрока): точечная проверка одного пира
			// через Find — LoadingPeerKeys() строил LINQ-список под локом реестра ради
			// одного Contains. Пира без записи в реестре loading не считаем
			if (MultiplayerState.JoinReplay)
			{
				var peer = HostPeerRegistry.Find(peerKey);
				if (peer != null && peer.Phase != HostPeerPhase.Ready)
				{
					return;
				}
			}
			SendReliableWithRetry(peerKey, FrameKindCursorBin, payload, blocking: false, "Cursor", -1, priority: false, 0);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("NetSession.SendCursorToPeer", swallowed);
		}
	}
}
