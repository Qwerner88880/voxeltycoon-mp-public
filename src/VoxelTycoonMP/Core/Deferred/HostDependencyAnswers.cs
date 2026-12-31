using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Хост: что стало с объектом, которого ждёт гость, — по живому миру и журналу недавних сносов.
internal static class HostDependencyAnswers
{
	// зеркало клиентского DependencyQueryScheduler.MaxKeysPerQuery: честный клиент
	// шлёт не больше, а хост под каждый ключ строит статусы по живому индексу мира
	// и эхом возвращает весь массив — без потолка это неограниченная обработка
	private const int MaxQueryKeys = 32;

	private sealed class State
	{
		public DependencyRemovalJournal Removals;
	}

	private static readonly SessionData<State> World = new();

	private static DependencyRemovalJournal Journal()
	{
		return World.Current.Removals ??= new DependencyRemovalJournal();
	}

	internal static void NoteRemoved(List<string> keys, long worldSeq, float now)
	{
		Journal().BindWorld(MultiplayerState.WorldInstanceId, now);
		Journal().Record(keys, worldSeq, now);
	}

	internal static void ForgetRemovals()
	{
		World.Current.Removals = null;
	}

	internal static void Answer(NetMessage msg, int peerKey)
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
			if (msg.DependencyKeys.Length > MaxQueryKeys)
			{
				MpLog.Info(
					$"DEP-QUERY from peer {peerKey}: {msg.DependencyKeys.Length} key(s) over cap {MaxQueryKeys} — ignored");
				return;
			}
			if (!string.Equals(msg.WorldInstanceId, MultiplayerState.WorldInstanceId, StringComparison.Ordinal))
			{
				MpLog.Info($"DEP-QUERY from peer {peerKey}: stale world — ignored");
				return;
			}
			float now = Time.unscaledTime;
			Journal().BindWorld(MultiplayerState.WorldInstanceId, now);
			var liveKeys = SessionContext.IsRunning ? LiveBuildings.Keys() : null;
			byte[] statuses = new byte[msg.DependencyKeys.Length];
			long[] worldSeqs = new long[msg.DependencyKeys.Length];
			int removedCount = 0;
			int existsCount = 0;
			int missingCount = 0;
			int invalidCount = 0;
			for (int i = 0; i < msg.DependencyKeys.Length; i++)
			{
				string key = msg.DependencyKeys[i];
				if (!DependencyKeys.TryParse(key, out var _))
				{
					statuses[i] = (byte)DependencyKeyStatus.InvalidKey;
					invalidCount++;
				}
				else if (Journal().TryGetRecent(key, now, out long worldSeq))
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
}
