using System;
using System.Collections.Generic;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Маршрутизатор сообщений Handle() и его обвязка: join-gate буфер, версионные снапшоты, релей.
public partial class ModEntry
{
	private void Handle(NetMessage msg, int senderPeerKey = 0)
	{
		if (NetTrace.IsNoisy(msg.Type))
		{
			string noisyDescription = NetTrace.Describe(msg);
			var net = Net;
			MpLog.Dbg($"RX {noisyDescription}{((net != null && net.IsHost) ? " (host)" : " (client)")}");
		}
		else
		{
			string description = NetTrace.Describe(msg);
			var session = Net;
			MpLog.Info($"RX {description}{((session != null && session.IsHost) ? " (host)" : " (client)")}");
		}
		if (!DirectionAccepts(msg.Type))
		{
			NoteMisdirected(msg.Type, senderPeerKey);
			return;
		}
		if (HostApplySide && !ReplayingJournal && HasOversizedCommandReason(msg))
		{
			MpLog.Info($"RX-REASON-TOO-LONG: {msg.Type} len={msg.Reason.Length} peer={senderPeerKey} — отклонено");
			MpOpContext.Reject("reason_too_long");
			return;
		}
		// Права гостей проверяются здесь один раз, по таблице MessageClassification —
		// обработчики команд их не перепроверяют. В краш-реплее не проверяем: запись
		// журнала уже прошла права до краха.
		if (HostApplySide && !ReplayingJournal)
		{
			string deniedReason = PermissionDeniedReasonOf(msg.Type);
			if (deniedReason != null)
			{
				MpLog.Info($"PERM-DENIED {msg.Type} seq={msg.OpSeq} peer={senderPeerKey} ({deniedReason})");
				MpOpContext.Reject(deniedReason);
				return;
			}
		}
		EnsureMsgHandlers();
		if (_msgHandlers.TryGetValue(msg.Type, out var handler))
		{
			handler(msg, senderPeerKey);
		}
		else
		{
			NoteUnhandled(msg.Type, senderPeerKey);
		}
	}

	// Сообщение принимается только той стороной, которой оно адресовано по таблице
	// (MsgDirection). Хостовая сторона — и краш-реплей (HostApplySide): он идёт до
	// BeginHosting, когда Net ещё нет.
	private static bool DirectionAccepts(MsgType type)
	{
		switch (MessageClassification.DirectionOf(type))
		{
			case MsgDirection.ToHost:
				return HostApplySide || Net != null && Net.IsHost;
			case MsgDirection.ToClient:
				return Net != null && !Net.IsHost;
			default:
				return true;
		}
	}

	// Поле Reason читают только служебные сообщения хоста (AdmissionDenied/Tainted/
	// ChronicleEvent); у команд это свободный хвост, который никто не использует
	// (RenameIntent его не читает). Многомегабайтный Reason раздувал JSON команды,
	// а с ним — удерживаемое кольцо OpJournal (до ResetWorld). Живые команды с
	// таким хвостом отклоняем до применения; краш-реплей доверяет журналу.
	internal const int MaxCommandReasonChars = 1024;

	internal static bool HasOversizedCommandReason(NetMessage msg)
	{
		return msg != null
			&& MessageClassification.IsCommand(msg.Type)
			&& msg.Reason != null
			&& msg.Reason.Length > MaxCommandReasonChars;
	}

	private static readonly Dictionary<MsgType, float> _misdirectedLoggedAt = new();

	// Исправный пир таких сообщений не шлёт: это либо ошибка в коде отправки, либо чужой клиент.
	// В лог — не чаще раза в 30 с на тип.
	private static void NoteMisdirected(MsgType type, int senderPeerKey)
	{
		float now = UnityEngine.Time.unscaledTime;
		if (_misdirectedLoggedAt.TryGetValue(type, out var loggedAt) && now - loggedAt < 30f)
		{
			return;
		}
		_misdirectedLoggedAt[type] = now;
		var net = Net;
		MpLog.Info(
			$"RX-MISDIRECTED: {type} ({MessageClassification.DirectionOf(type)}) от пира {senderPeerKey} пришло "
				+ $"{((net != null && net.IsHost) ? "хосту" : "клиенту")} — отброшено");
	}

	private static readonly Dictionary<MsgType, float> _unhandledLoggedAt = new();

	// Соединение без Hello прислало хосту не команду. В лог — не чаще раза в 30 с на тип
	// (счётчик общий с NoteMisdirected: поток от одного соединения).
	private static void NoteUnadmitted(MsgType type, int senderPeerKey)
	{
		float now = UnityEngine.Time.unscaledTime;
		if (_misdirectedLoggedAt.TryGetValue(type, out var loggedAt) && now - loggedAt < 30f)
		{
			return;
		}
		_misdirectedLoggedAt[type] = now;
		MpLog.Info($"RX-UNADMITTED: {type} от пира {senderPeerKey} без Hello — отброшено");
	}

	// Валидное значение enum без записи в _msgHandlers: сетевой фильтр Enum.IsDefined
	// (TryDecodeInboxMessage) такое пропускает, а DISPATCH-COVERAGE в EnsureMsgHandlers
	// проверяет таблицу только при её построении. Legacy/PumpFlow — осознанно без
	// хендлера (контракт MessageClassification), их тихий пропуск — норма; для остальных
	// это регресс таблицы. В лог — не чаще раза в 30 с на тип (как NoteMisdirected).
	private static void NoteUnhandled(MsgType type, int senderPeerKey)
	{
		if (MessageClassification.IsLegacy(type) || MessageClassification.IsPumpFlow(type))
		{
			return;
		}
		float now = UnityEngine.Time.unscaledTime;
		if (_unhandledLoggedAt.TryGetValue(type, out var loggedAt) && now - loggedAt < 30f)
		{
			return;
		}
		_unhandledLoggedAt[type] = now;
		MpLog.Info(
			$"RX-UNHANDLED: {type} от пира {senderPeerKey} без записи в _msgHandlers — отброшено (регресс EnsureMsgHandlers?)");
	}

	private static bool IsWorldConfirmation(NetMessage msg)
	{
		switch (msg.Type)
		{
			case MsgType.BuildConfirmed:
			case MsgType.TrackBuildConfirmed:
			case MsgType.DemolishConfirmed:
			case MsgType.VehicleLifecycle:
			case MsgType.RouteSyncMsg:
			case MsgType.VehicleSetEnabledIntent:
				return true;
			default:
				return false;
		}
	}

	internal static void ApplyVersionSnapshots(NetMessage msg)
	{
		if (msg.SnapshotKeys == null || msg.SnapshotRoutes == null)
		{
			return;
		}
		// Хост кладёт в SnapshotKeys только «S:»-ключи (CommandPipeline.BuildVersionSync):
		// клиентской «C:»-ветки и применения SnapshotVehicles нет — машины поднимает
		// miss-ресинк; ассоциативный проход по ключам оставлен только для расписаний
		int routeIndex = 0;
		for (int i = 0; i < msg.SnapshotKeys.Length; i++)
		{
			try
			{
				string key = msg.SnapshotKeys[i];
				if (key.StartsWith("S:") && routeIndex < msg.SnapshotRoutes.Length)
				{
					var schedule = msg.SnapshotRoutes[routeIndex++];
					if (schedule != null)
					{
						RouteSync.ApplyRoute(schedule);
					}
				}
			}
			catch (Exception ex)
			{
				MpLog.Error($"ApplyVersionSnapshots failed for {msg.SnapshotKeys[i]}: {ex.Message}");
			}
		}
	}

	internal static void RelayToOthers(NetMessage msg, int senderPeerKey)
	{
		try
		{
			if (Net == null || !Net.IsHost)
			{
				return;
			}
			// VT205-08: социальный релей — только канонические поля (allow-list) и
			// с байтовым потолком; исходный NetMessage с мусором в чужих полях
			// (600 КБ RenameName) больше не уходит каждому пиру.
			string json = SocialRelay.IsSocialRelayType(msg.Type) ? SocialRelay.SerializeSocialRelay(msg) : MpJson.Serialize(msg);
			if (json == null)
			{
				return;
			}
			foreach (var peerObject in NetSession.PeerObjects)
			{
				// состояние сессии — только допущенному соединению (после Hello)
				if (peerObject.Key != senderPeerKey && NetSession.AcceptsSessionState(peerObject.Key))
				{
					NetSession.SendToPeerKey(peerObject.Key, json);
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"RelayToOthers failed: {ex.Message}");
		}
	}

	private void FlushJoinGateBuffer(int peerKey)
	{
		try
		{
			if (!JoinGateBuffer.TryTake(peerKey, out var buffered))
			{
				return;
			}
			MpLog.Info($"JOIN-GATE: возвращаю {buffered.Count} буферизованных команд пира {peerKey} в общий конвейер");
			// Ре-инъекция в Inbox с тегом gen|peer, а не прямой Handle(): прямой вызов
			// обходил OperationStreams/MpOpContext — команды атрибутировались компании
			// хоста, не дедуплицировались и не получали ack. Через Inbox каждая
			// пройдёт полный гейт (пир уже Ready, Begin назначит правильного актёра)
			if (Net == null || !Net.IsActive)
			{
				MpLog.Info($"JOIN-GATE: сессия закрыта — буфер пира {peerKey} отброшен");
				return;
			}
			int droppedByBudget = 0;
			foreach (string json in buffered)
			{
				try
				{
					if (!NetSession.TryEnqueueInbox(NetSession.CurrentGeneration, peerKey, json))
					{
						droppedByBudget++;
					}
				}
				catch (Exception ex)
				{
					MpLog.Error($"JOIN-GATE flush: {ex.Message}");
				}
			}
			if (droppedByBudget > 0)
			{
				MpLog.Info($"JOIN-GATE: {droppedByBudget} buffered command(s) of peer {peerKey} dropped by inbound budget");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"FlushJoinGateBuffer: {ex.Message}");
		}
	}

	/// <summary>reason-id, если тип команды сейчас запрещён правами; null — разрешено.</summary>
	/// <summary>reason-id, если тип команды сейчас запрещён правами; null — разрешено.</summary>
	private static string PermissionDeniedReasonOf(MsgType type)
	{
		switch (MessageClassification.PermissionOf(type))
		{
			case MsgRequiredPermission.Buildings:
				return Permissions.Buildings ? null : "no_rights_buildings";
			case MsgRequiredPermission.Tracks:
				return Permissions.Tracks ? null : "no_rights_tracks";
			case MsgRequiredPermission.Demolish:
				return Permissions.Demolish ? null : "no_rights_demolish";
			case MsgRequiredPermission.Vehicles:
				return Permissions.Vehicles ? null : "no_rights_vehicles";
			case MsgRequiredPermission.Terrain:
				return Permissions.Terrain ? null : "no_rights_terrain";
			case MsgRequiredPermission.Electrification:
				return Permissions.Electrification ? null : "no_rights_electrification";
			case MsgRequiredPermission.Research:
				return Permissions.Research ? null : "no_rights_research";
			case MsgRequiredPermission.RegionLicense:
				return Permissions.RegionLicense ? null : "no_rights_region_license";
			case MsgRequiredPermission.Finance:
				return Permissions.Finance ? null : "no_rights_finance";
			default:
				return null;
		}
	}
}
