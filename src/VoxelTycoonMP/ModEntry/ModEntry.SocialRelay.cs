using System;
using System.Text;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// VT205-08: релей социальных сообщений (LookHere/CameraPosition/PlayerLeaving) шлёт
// ТОЛЬКО канонический allow-list полей. Раньше RelayToOthers/Broadcast сериализовали
// исходный NetMessage целиком, и 600 КБ в неиспользуемом поле (например RenameName)
// уходили каждому Steam-пиру; SNS отвечал k_EResultInvalidParam, а outbox считал это
// фатальной ошибкой соединения и рвал ВСЕХ Steam-гостей.
public partial class ModEntry
{
	// Потолок итогового UTF-8 JSON релея. Канонические поля крошечные; запас в разы
	// меньше лимита одного сообщения SNS (512 КБ), так что кадр не может его пробить.
	internal const int SocialRelayMaxBytes = 8 * 1024;

	private const int SocialRelayNameMaxChars = 64;

	private const int SocialRelayAttemptMaxChars = 64;

	internal static bool IsSocialRelayType(MsgType type)
	{
		return type == MsgType.LookHere || type == MsgType.CameraPosition || type == MsgType.PlayerLeaving;
	}

	// Каноническая копия сообщения: перечислены ТОЛЬКО поля, которые читает приёмник
	// (см. PresenceMarkers.Apply, CursorSync.HandleRemoteCamera, HandleCase_PlayerLeaving).
	// Всё остальное (RenameName, LogText, любые массивы и DTO) в релей не попадает.
	internal static NetMessage CanonicalSocialRelay(NetMessage msg)
	{
		if (msg == null)
		{
			return null;
		}
		switch (msg.Type)
		{
			case MsgType.LookHere:
				return new NetMessage
				{
					Type = MsgType.LookHere,
					ActorPlayerId = msg.ActorPlayerId,
					PlayerName = ClipText(msg.PlayerName, SocialRelayNameMaxChars),
					ActionX = msg.ActionX,
					ActionY = msg.ActionY,
					ActionZ = msg.ActionZ
				};
			case MsgType.CameraPosition:
				return new NetMessage
				{
					Type = MsgType.CameraPosition,
					ActorPlayerId = msg.ActorPlayerId,
					PlayerName = ClipText(msg.PlayerName, SocialRelayNameMaxChars),
					JoinAttemptId = ClipText(msg.JoinAttemptId, SocialRelayAttemptMaxChars),
					ActionX = msg.ActionX,
					ActionY = msg.ActionY,
					ActionZ = msg.ActionZ,
					CameraDistance = msg.CameraDistance
				};
			case MsgType.PlayerLeaving:
				return new NetMessage
				{
					Type = MsgType.PlayerLeaving,
					ActorPlayerId = msg.ActorPlayerId,
					JoinAttemptId = ClipText(msg.JoinAttemptId, SocialRelayAttemptMaxChars)
				};
			default:
				return null;
		}
	}

	internal static string SerializeSocialRelay(NetMessage msg)
	{
		return SerializeSocialRelay(msg, SocialRelayMaxBytes);
	}

	// null = кадр не социальный/невалидный либо не прошёл байтовый потолок — вызывающий
	// просто не отправляет его (никаких разрывов соединения из-за размера кадра).
	internal static string SerializeSocialRelay(NetMessage msg, int maxBytes)
	{
		// Исключения сериализации пробрасываются вызывающему: оба пути релея
		// (RelayToOthers/HandleOnHost) уже в своих try/catch и не рассылают кадр.
		NetMessage canonical = CanonicalSocialRelay(msg);
		if (canonical == null)
		{
			return null;
		}
		string json = MpJson.Serialize(canonical);
		int byteCount = Encoding.UTF8.GetByteCount(json);
		if (maxBytes > 0 && byteCount > maxBytes)
		{
			MpLog.Info($"SOCIAL-RELAY drop: {msg.Type} frame {byteCount}B > {maxBytes}B");
			return null;
		}
		return json;
	}

	private static string ClipText(string text, int maxLength)
	{
		if (string.IsNullOrEmpty(text))
		{
			return "";
		}
		return MpUi.Sanitize(text, maxLength);
	}

	private void AppendPlayerAttempts(NetMessage roster)
	{
		var attempts = _cursorSync.ConfirmedAttemptsSnapshot();
		int[] playerIds = roster.PlayerIds;
		roster.PlayerAttempts = new string[playerIds?.Length ?? 0];
		for (int i = 0; i < roster.PlayerAttempts.Length; i++)
		{
			int playerId = playerIds[i];
			roster.PlayerAttempts[i] = (playerId != 0 && attempts.TryGetValue(playerId, out var attemptId)) ? attemptId : null;
		}
	}
}
