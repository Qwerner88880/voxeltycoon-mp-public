using System;
using Newtonsoft.Json;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Обработчики сообщений общения: камеры, чат, метки, летопись.
internal sealed class SocialMessages
{
	private readonly CursorSync _cursorSync;

	private readonly Func<LiveTestWorld> _liveTestOf;

	// создаётся при первом обращении
	private LiveTestWorld _liveTest => _liveTestOf();

	internal SocialMessages(CursorSync cursorSync, Func<LiveTestWorld> liveTest)
	{
		_cursorSync = cursorSync;
		_liveTestOf = liveTest;
	}

	// MsgType.CameraPosition
	internal void HandleCase_CameraPosition(NetMessage msg, int senderPeerKey)
	{
		if (SessionContext.Net.IsHost)
		{
			// pacing релея, как у LogShare ниже: честный отправитель шлёт камеру не чаще 1/с
			// (CameraSendInterval в CursorSync.SendMyCamera), а misconduct-клиент — с частотой
			// канала (PumpInbox до 100 сообщений/кадр), и хост усиливал бы каждый пакет всем
			if (!HostRequestThrottle.Allow(senderPeerKey, HostRequestThrottle.CameraPosition, 0.5f))
			{
				return;
			}
			msg.ActorPlayerId = OperationStreams.PlayerIdOf(senderPeerKey);
			// имя камеры — с реестра хоста, как у курсора
			msg.PlayerName = PlayerRegistry.NameOf(msg.ActorPlayerId);
			msg.JoinAttemptId = _cursorSync.AttemptOfPeer(senderPeerKey) ?? msg.JoinAttemptId;
			if (_cursorSync.IsFromConfirmedAttempt(msg.ActorPlayerId, msg.JoinAttemptId))
			{
				_cursorSync.HandleRemoteCamera(msg);
				ModEntry.RelayToOthers(msg, senderPeerKey);
			}
		}
		else if (_cursorSync.IsFromConfirmedAttempt(msg.ActorPlayerId, msg.JoinAttemptId))
		{
			_cursorSync.HandleRemoteCamera(msg);
		}
	}

	// MsgType.Chat
	internal void HandleCase_Chat(NetMessage msg, int senderPeerKey)
	{
		if (SessionContext.Net.IsHost)
		{
			ChatLog.HandleOnHost(msg, senderPeerKey);
		}
		else
		{
			ChatLog.ApplyIncoming(msg);
		}
	}

	// MsgType.LogShare
	internal void HandleCase_LogShare(NetMessage msg, int senderPeerKey)
	{
		// AppendShared — синхронный File.AppendAllText на главном потоке: без троттла
		// модифицированный/зацикленный клиент писал до 80 КБ на сообщение с частотой
		// канала (PumpInbox до 100 сообщений/кадр). Честный отправитель (TickLogShare)
		// шлёт не чаще раза в 1.5с — окно 1с его не задевает; сообщения хоста на клиенте
		// идут с senderPeerKey==0 и троттлом не трогаются.
		if (!HostRequestThrottle.Allow(senderPeerKey, HostRequestThrottle.LogShare, 1f))
		{
			return;
		}
		const int MaxLogTextLength = 80000;
		if (msg.LogText != null && msg.LogText.Length > MaxLogTextLength)
		{
			return;
		}
		// Наблюдатель доставки драйвера прогона: строки LIVETEST-ACTION хоста идут драйверу
		// независимо от местной настройки ShareLogs (настройка запрещает общий файл, а не разбор
		// уже пришедшего сообщения)
		_liveTest.FeedLiveTestLogShare(msg.LogText,
			LiveTest.Active && msg.LogFrom == LiveTest.HistoryLabel);
		// чужие строки лога только дописываются в общий файл; к миру отношения не имеют
		if (MpSettings.Data.ShareLogs && !string.IsNullOrEmpty(msg.LogText))
		{
			// W-04: источник определяет получатель по фактическому peer, а не
			// произвольный LogFrom отправителя.
			string source = senderPeerKey == 0 ? "host" : "guest-" + senderPeerKey;
			MpLog.AppendShared(source, msg.LogText);
		}
	}

	// MsgType.ChatRejected
	internal void HandleCase_ChatRejected(NetMessage msg, int senderPeerKey)
	{
		ChatLog.ApplyRejection(msg);
	}

	// MsgType.LookHere
	internal void HandleCase_LookHere(NetMessage msg, int senderPeerKey)
	{
		if (SessionContext.Net.IsHost)
		{
			PresenceMarkers.HandleOnHost(msg, senderPeerKey);
		}
		else
		{
			PresenceMarkers.Apply(msg);
		}
	}

	// MsgType.ChronicleEvent
	internal void HandleCase_ChronicleEvent(NetMessage msg, int senderPeerKey)
	{
		Chronicle.Apply(msg.Reason);
	}

	// MsgType.ChronicleSnapshot
	internal void HandleCase_ChronicleSnapshot(NetMessage msg, int senderPeerKey)
	{
		try
		{
			string[] chronicleEvents = JsonConvert.DeserializeObject<string[]>(msg.Reason ?? "[]");
			if (chronicleEvents != null)
			{
				for (int eventIndex = 0; eventIndex < chronicleEvents.Length; eventIndex++)
				{
					Chronicle.Apply(chronicleEvents[eventIndex]);
				}
			}
			return;
		}
		catch (Exception ex)
		{
			// летопись — уведомления игрока: состояние мира не меняет, лента обновится следующим снимком
			MpLog.Swallowed("ModEntry.HandleCase_ChronicleSnapshot", ex);
			return;
		}
	}
}
