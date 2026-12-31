using System;

namespace VoxelTycoonMP.Net;

/// <summary>Исход отправки кадра через bulk-канал.</summary>
public enum BulkSendResult
{
	/// <summary>Bulk-канала нет (ещё не подключился) — можно идти по главному каналу.</summary>
	NoChannel,

	Sent,

	/// <summary>Буфер отправки Steam полон (SnsSendLimitException) — канал ЖИВ, подождать и повторить.
	/// Ранее считался смертью канала: чанк 500КБ против буфера 512КБ рвал передачу на втором чанке.</summary>
	Busy,

	/// <summary>Канал сломан (закрыт/иная ошибка) — удалён из реестра.</summary>
	Dead
}

// Bulk-каналы передачи сейва поверх SNS в обход основной надёжной очереди.
public partial class NetSession
{
	public static BulkSendResult TrySendBulk(int peerKey, byte kind, byte[] payload)
	{
		if (!BulkChannels.TryGetValue(peerKey, out var channel))
		{
			return BulkSendResult.NoChannel;
		}
		try
		{
			((Action<byte, byte[]>)channel[BulkSend])(kind, payload);
			// учёт трафика, как в outbox-пути (NetSession.Outbox): только при успехе —
			// кадр реально принят транспортом; Busy-ретраи вызывающего иначе считались бы дважды
			NoteTxBytes(kind, (payload?.Length ?? 0) + 9);
			NoteWire(received: false, kind, payload?.Length ?? 0);
			return BulkSendResult.Sent;
		}
		// по имени типа, а не catch (SnsSendLimitException): делегат канала лежит в общем
		// слоте AppDomain и бросает исключение той копии сборки, что создала соединение, —
		// у другой копии это чужой тип, и «буфер полон» считался бы смертью канала
		// (так же сделано в очереди отправки, NetSession.Outbox)
		catch (Exception ex) when (ex.GetType().Name == nameof(SnsSendLimitException))
		{
			return BulkSendResult.Busy;
		}
		catch (Exception ex)
		{
			MpLog.Info($"Bulk channel send failed — closing (main channel fallback): {ex.Message}");
			BulkChannels.TryRemove(peerKey, out var dead);
			// close-делегат обязателен и здесь: опрос SNS идёт только по реестру
			// BulkChannels — без закрытия живое соединение оставалось открытым навсегда
			TryCloseBulkChannel(dead);
			return BulkSendResult.Dead;
		}
	}

	public static void CloseBulk(int peerKey)
	{
		if (BulkChannels.TryRemove(peerKey, out var channel))
		{
			TryCloseBulkChannel(channel);
		}
	}

	private static void TryCloseBulkChannel(object[] channel)
	{
		if (channel == null)
		{
			return;
		}
		try
		{
			((Action)channel[BulkClose])();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"Bulk close: {ex.Message}");
		}
	}

	private static bool IsBulkType(MsgType t)
	{
		// из единой таблицы классификации (прежде — ручной switch на 21 тип)
		return MessageClassification.IsBulk(t);
	}

	public void SendToHostStream(byte[] payload)
	{
		// null-гард как в SendCursorToHost: null-payload упал бы в делегате отправки
		// outbox-воркера и трактовался бы там как фатальная ошибка канала (DisconnectPeer)
		if (payload == null || !PeerSenders.ContainsKey(0))
		{
			return;
		}
		try
		{
			SendReliableWithRetry(0, FrameKindStream, payload, blocking: false, "SendToHostStream", -1, priority: false, 0);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("NetSession.SendToHostStream", swallowed);
		}
	}
}
