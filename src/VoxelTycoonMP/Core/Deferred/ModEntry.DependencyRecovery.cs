using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

/// <summary>Исход проверки ключа зависимости хостом (NetMessage.DependencyStatuses).</summary>
public enum DependencyKeyStatus : byte
{
	/// <summary>есть в живом индексе — клиент ждёт готовности.</summary>
	Exists = 0,

	/// <summary>в индексе нет и недавно не удалялся — считать недостающим.</summary>
	Missing = 1,

	/// <summary>недавно удалён хостом (с worldSeq) — терминальный отказ.</summary>
	RemovedByHost = 2,

	/// <summary>ключ не разбирается — терминальный отказ.</summary>
	InvalidKey = 3
}

// Восстановление зависших ожиданий: клиент спрашивает хоста о судьбе объекта, хост отвечает; сводка исходов операций.
public partial class ModEntry
{
	private DependencyQueryScheduler _depQueryScheduler;

	private static float _nextOutcomeQueryAt;

	// зеркало клиентского DependencyQueryScheduler.MaxKeysPerQuery: честный клиент
	// шлёт не больше, а хост под каждый ключ строит статусы по живому индексу мира
	// и эхом возвращает весь массив — без потолка это неограниченная обработка
	private const int MaxDependencyQueryKeys = 32;

	private static void HandleDependencyQuery(NetMessage msg, int peerKey)
	{
		try
		{
			if (msg?.DependencyKeys == null || msg.DependencyKeys.Length == 0)
			{
				return;
			}
			// каждый принятый запрос строит живой индекс мира (LiveDependencyKeys:
			// полный обход зданий) — без троттла модифицированный клиент гнал их
			// до сотни за кадр. Честный клиент шлёт не чаще DependencyQueryScheduler
			// .MinIntervalSeconds (5с), поэтому окно 4с его не задевает.
			if (!HostRequestThrottle.Allow(peerKey, HostRequestThrottle.DependencyQuery, 4f))
			{
				return;
			}
			if (msg.DependencyKeys.Length > MaxDependencyQueryKeys)
			{
				MpLog.Info(
					$"DEP-QUERY from peer {peerKey}: {msg.DependencyKeys.Length} key(s) over cap {MaxDependencyQueryKeys} — ignored");
				return;
			}
			if (!string.Equals(msg.WorldInstanceId, MultiplayerState.WorldInstanceId, StringComparison.Ordinal))
			{
				MpLog.Info($"DEP-QUERY from peer {peerKey}: stale world — ignored");
				return;
			}
			float now = Time.unscaledTime;
			_removalJournal ??= new DependencyRemovalJournal();
			_removalJournal.BindWorld(MultiplayerState.WorldInstanceId, now);
			var liveKeys = _instance?.LiveDependencyKeys();
			byte[] statuses = new byte[msg.DependencyKeys.Length];
			long[] worldSeqs = new long[msg.DependencyKeys.Length];
			int removedCount = 0;
			int existsCount = 0;
			int missingCount = 0;
			int invalidCount = 0;
			for (int i = 0; i < msg.DependencyKeys.Length; i++)
			{
				string key = msg.DependencyKeys[i];
				if (!TryParseDependencyKey(key, out var _))
				{
					statuses[i] = (byte)DependencyKeyStatus.InvalidKey;
					invalidCount++;
				}
				else if (_removalJournal.TryGetRecent(key, now, out long worldSeq))
				{
					statuses[i] = (byte)DependencyKeyStatus.RemovedByHost;
					worldSeqs[i] = worldSeq;
					removedCount++;
				}
				else if (liveKeys != null && liveKeys.Contains(key))
				{
					statuses[i] = (byte)DependencyKeyStatus.Exists;
					existsCount++;
				}
				else
				{
					statuses[i] = (byte)DependencyKeyStatus.Missing;
					missingCount++;
				}
			}
			NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
			{
				Type = MsgType.DependencyStatus,
				RequestId = msg.RequestId,
				WorldInstanceId = MultiplayerState.WorldInstanceId,
				DependencyKeys = msg.DependencyKeys,
				DependencyStatuses = statuses,
				DependencyWorldSeqs = worldSeqs
			}));
			MpLog.Info(
				$"DEP-QUERY from peer {peerKey}: {msg.DependencyKeys.Length} key(s) -> removed={removedCount} exists={existsCount} "
					+ $"missing={missingCount} invalid={invalidCount}");
		}
		catch (Exception ex)
		{
			MpLog.Error($"HandleDependencyQuery failed: {ex.Message}");
		}
	}

	private static void HandleDependencyStatus(NetMessage msg)
	{
		try
		{
			(_instance?._depQueryScheduler)?.HandleStatus(msg.RequestId, msg.WorldInstanceId,
				msg.DependencyKeys, msg.DependencyStatuses, msg.DependencyWorldSeqs);
		}
		catch (Exception ex)
		{
			MpLog.Error($"HandleDependencyStatus failed: {ex.Message}");
		}
	}

	private void OnDependencyTerminal(string key, byte status, long worldSeq)
	{
		try
		{
			var registry = _dependencyRegistry;
			if (registry == null)
			{
				return;
			}
			var waiting = registry.RecoveryJsonsWaitingKey(key);
			if (waiting == null)
			{
				return;
			}
			string source = (DependencyKeyStatus)status == DependencyKeyStatus.RemovedByHost ? $"dependency removed by host (worldSeq={worldSeq})" : "dependency ref invalid";
			string playerMessageKey = (DependencyKeyStatus)status == DependencyKeyStatus.RemovedByHost ? "mp_dependency_removed" : "mp_dependency_invalid";
			foreach (string json in waiting)
			{
				ExpireDeferredJson(json, source, terminal: true, playerMessageKey);
				_deferredStatExpired++;
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"OnDependencyTerminal failed: {ex.Message}");
		}
	}

	private void DependencyRecoveryTick()
	{
		try
		{
			var net = Net;
			if (net == null || !net.IsActive || net.IsHost || !MpSettings.Data.DependencyWakeups)
			{
				return;
			}
			_depQueryScheduler ??= new DependencyQueryScheduler(() => Time.unscaledTime, () => ++_resyncRequestSeq, key =>
				{
					if (TryResolveRecoveryResyncRef(key, out var reference) && reference != null)
					{
						BuildingResyncRequests.Request(reference, "dependency query: exists at host");
					}
				}, OnDependencyTerminal, MpLog.Info);
			var waitingKeys = _dependencyRegistry?.RecoveryRemainingKeys();
			_depQueryScheduler.TrackWaiting(waitingKeys);
			_depQueryScheduler.Tick();
			if (_depQueryScheduler.TryBeginQuery(MultiplayerState.ClientWorldInstanceId, out var requestId, out var keys))
			{
				net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.DependencyQuery,
					RequestId = requestId,
					WorldInstanceId = MultiplayerState.ClientWorldInstanceId,
					DependencyKeys = keys
				}));
				MpLog.Info($"DEP-QUERY sent: {keys.Length} key(s), request {requestId}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"DependencyRecoveryTick failed: {ex.Message}");
		}
	}

	private static void SendOutcomeQueryIfClient()
	{
		try
		{
			var net = Net;
			if (net != null && net.IsActive && !net.IsHost && net.IsConnected && Time.unscaledTime >= _nextOutcomeQueryAt)
			{
				_nextOutcomeQueryAt = Time.unscaledTime + 5f;
				net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.OutcomeQuery,
					JoinNonce = MultiplayerState.ClientJoinNonce
				}));
				MpLog.Info("OUTCOME-QUERY sent (unknown ops pending)");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendOutcomeQueryIfClient failed: {ex.Message}");
		}
	}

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

	/// <summary>VT205-06: сводка исхода адресуется пиру по его каноническому nonce.
	/// Вызывающий не передаёт nonce из сообщения — берём его из HostPeerRegistry, а
	/// до Open (Hello-путь) — из потока, только что зарегистрированного за пиром.</summary>
	private static void SendOperationSummary(int peerKey)
	{
		try
		{
			var opSeqs = new List<long>();
			var outcomes = new List<byte>();
			var worldSeqs = new List<long>();
			string nonce = HostPeerRegistry.Find(peerKey)?.JoinNonce;
			if (string.IsNullOrEmpty(nonce))
			{
				nonce = OperationStreams.NonceOfPeer(peerKey);
			}
			if (string.IsNullOrEmpty(nonce))
			{
				MpLog.Info($"OPSTREAM summary skipped for peer {peerKey}: no registered nonce");
				return;
			}
			OperationStreams.GetSummary(peerKey, nonce, opSeqs, outcomes, worldSeqs);
			if (opSeqs.Count != 0)
			{
				NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
				{
					Type = MsgType.OperationSummary,
					// ответ адресован владельцу nonce: клиент сверяет его со своим
					JoinNonce = nonce,
					SummaryOpSeqs = opSeqs.ToArray(),
					SummaryOutcomes = outcomes.ToArray(),
					SummaryWorldSeqs = worldSeqs.ToArray()
				}));
				MpLog.Info($"OPSTREAM summary sent to peer {peerKey}: {opSeqs.Count} terminal op(s)");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendOperationSummary failed: {ex.Message}");
		}
	}
}
