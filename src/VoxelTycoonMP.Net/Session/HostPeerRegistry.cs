using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace VoxelTycoonMP.Net;

// Хост: состояние каждого подключённого игрока (стадия входа, nonce входа, компания) и очередь сообщений, накопленных, пока он грузил мир.
public static class HostPeerRegistry
{
	private static readonly object Gate = new();

	private static readonly Dictionary<int, HostPeerState> Peers = new();

	private const int MaxReplayPerPeer = 10000;

	private const long MaxReplayBytesPerPeer = 16L * 1024 * 1024;

	private static readonly HashSet<int> IntentionalPeerKeys = new();

	// схлопывание — из MessageClassification (прежде магические числа
	// {9,8,15,55,59}, хрупкие к перестановке енума; CameraPosition в тот список
	// попала много позже самого типа)

	public static HostPeerState Open(int peerKey, string playerName, string joinNonce)
	{
		lock (Gate)
		{
			var peer = new HostPeerState
			{
				PeerKey = peerKey,
				PlayerName = playerName ?? "",
				JoinNonce = joinNonce ?? ""
			};
			Peers[peerKey] = peer;
			return peer;
		}
	}

	public static HostPeerState Find(int peerKey)
	{
		lock (Gate)
		{
			return Peers.TryGetValue(peerKey, out var peer) ? peer : null;
		}
	}

	/// <summary>Пир по одноразовому join-nonce: для восстановления контекста актора
	/// при повторном применении отложенной операции (у сообщения нет peerKey).</summary>
	public static HostPeerState FindByNonce(string joinNonce)
	{
		if (string.IsNullOrEmpty(joinNonce))
		{
			return null;
		}
		lock (Gate)
		{
			foreach (var peer in Peers.Values)
			{
				if (peer != null && peer.JoinNonce == joinNonce)
				{
					return peer;
				}
			}
			return null;
		}
	}

	public static void SetPhase(int peerKey, HostPeerPhase phase)
	{
		lock (Gate)
		{
			if (Peers.TryGetValue(peerKey, out var peer))
			{
				peer.Phase = phase;
			}
		}
	}

	public static bool MarkReady(int peerKey, out HostPeerState state)
	{
		lock (Gate)
		{
			if (Peers.TryGetValue(peerKey, out state))
			{
				state.Phase = HostPeerPhase.Ready;
				return true;
			}
			return false;
		}
	}

	public static void MarkIntentional(int peerKey)
	{
		lock (Gate)
		{
			IntentionalPeerKeys.Add(peerKey);
			if (Peers.TryGetValue(peerKey, out var peer))
			{
				peer.IntentionalLeave = true;
			}
		}
	}

	public static bool ConsumeIntentional(int peerKey)
	{
		lock (Gate)
		{
			return IntentionalPeerKeys.Remove(peerKey);
		}
	}

	public static List<int> AllPeerKeys()
	{
		// единственный перечислитель без лока: конкурентный Open/Remove мог кинуть
		// InvalidOperationException или отдать порванный снепшот (цикл в ModEntry)
		lock (Gate)
		{
			return new List<int>(Peers.Keys);
		}
	}

	public static List<int> LoadingPeerKeys()
	{
		lock (Gate)
		{
			return (from kv in Peers
					where kv.Value.Phase != HostPeerPhase.Ready
					select kv.Key).ToList();
		}
	}

	public static bool AnyLoading()
	{
		lock (Gate)
		{
			return Peers.Any(kv => kv.Value.Phase != HostPeerPhase.Ready);
		}
	}

	/// <summary> есть ли у любого пира недопитый replay-бэклог:
	/// окно джойна (JoinReplay) гасится только когда и он пуст — иначе свежие кадры
	/// обгоняли хвост, дренируемый по 120/0.25с (ReplayFlushBatch, ModEntry.Hosting.cs).</summary>
	public static bool AnyReplayRemaining()
	{
		lock (Gate)
		{
			return Peers.Any(kv => kv.Value.Replay.Count > 0);
		}
	}

	public static int Remove(int peerKey)
	{
		lock (Gate)
		{
			RemovePeerLocked(peerKey);
			return Peers.Count(kv => kv.Value.Phase != HostPeerPhase.Ready);
		}
	}

	// Запись ушла из Peers — снимаем и парную пометку «намеренного ухода»:
	// дисконнект-обработчик отсутствующую запись видит как wasReady=false и пометку
	// уже не спрашивает, а ключ монотонен (рецикла нет) — оставшись, он копился бы
	// в множестве до Clear() конца сессии
	private static void RemovePeerLocked(int peerKey)
	{
		Peers.Remove(peerKey);
		IntentionalPeerKeys.Remove(peerKey);
	}

	public static void EnqueueReplay(int peerKey, string json)
	{
		var peer = Find(peerKey);
		if (peer == null)
		{
			return;
		}
		lock (peer.ReplayGate)
		{
			if (peer.ReplayOverflow)
			{
				return;
			}
			long cost = ReplayCost(json);
			if (peer.Replay.Count >= MaxReplayPerPeer || peer.ReplayBytes + cost > MaxReplayBytesPerPeer)
			{
				MpLog.Error(
					$"REPLAY-OVERFLOW peer {peerKey} (count={peer.Replay.Count}, bytes={peer.ReplayBytes}, next={cost}) — dropping backlog and disconnecting for fresh baseline");
				peer.ReplayOverflow = true;
				while (peer.Replay.TryDequeue(out _))
				{
				}
				peer.ReplayBytes = 0;
			}
			else
			{
				peer.Replay.Enqueue(json);
				peer.ReplayBytes += cost;
			}
		}
	}

	private static long ReplayCost(string json)
	{
		return string.IsNullOrEmpty(json) ? 0 : (long)json.Length * 2 + 64;
	}

	private static string CollapsibleKey(string json)
	{
		try
		{
			int typePos = json.IndexOf("\"Type\":", StringComparison.Ordinal);
			if (typePos < 0)
			{
				return null;
			}
			int valueStart = typePos + 7;
			int valueEnd = json.IndexOf(',', valueStart);
			if (valueEnd < 0)
			{
				valueEnd = json.IndexOf('}', valueStart);
			}
			if (valueEnd < 0)
			{
				return null;
			}
			if (!int.TryParse(json.Substring(valueStart, valueEnd - valueStart).Trim(), out var parsed))
			{
				return null;
			}
			// collapsible/per-actor — из единой таблицы классификации
			if (!MessageClassification.IsCollapsible(parsed, out bool perActor))
			{
				return null;
			}
			if (perActor)
			{
				int actorPlayerId = ExtractIntField(json, "\"ActorPlayerId\":");
				return $"{parsed}:a{actorPlayerId}";
			}
			return parsed.ToString();
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("HostPeerRegistry.CollapsibleKey", swallowed);
			return null;
		}
	}

	private static int ExtractIntField(string json, string field)
	{
		try
		{
			int fieldPos = json.IndexOf(field, StringComparison.Ordinal);
			if (fieldPos < 0)
			{
				return 0;
			}
			int valueStart = fieldPos + field.Length;
			int valueEnd = json.IndexOf(',', valueStart);
			if (valueEnd < 0)
			{
				valueEnd = json.IndexOf('}', valueStart);
			}
			if (valueEnd < 0)
			{
				return 0;
			}
			return int.TryParse(json.Substring(valueStart, valueEnd - valueStart).Trim(), out int parsed) ? parsed : 0;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("HostPeerRegistry.ExtractIntField", swallowed);
			return 0;
		}
	}

	public static int FlushReplay(int peerKey, Action<string, int> send, int maxPerFlush = 80)
	{
		var peer = Find(peerKey);
		if (peer == null)
		{
			return 0;
		}
		// Схлопывание С СОХРАНЕНИЕМ ПОЗИЦИИ: раньше все collapsible
		// переносились в самый конец — TimeSync между двумя командами уезжал за
		// обе, меняя относительный порядок зависимых сообщений. Теперь дубликат
		// схлопывается, но ПОСЛЕДНЕЕ вхождение остаётся на своей позиции.
		// Дрейн и возврат — под тем же локом, что и парковка в EnqueueReplay:
		// без него кадр, запаркованный между дрейном и reflow (например, фоновым
		// потоком VTMP-FleetStream), вставал ПЕРЕД старым бэклогом — нарушая
		// инвариант «backlog раньше свежих» (перестановка world-кадров = рассинхрон).
		var drained = new List<string>(peer.Replay.Count);
		lock (peer.ReplayGate)
		{
			while (peer.Replay.TryDequeue(out var drainedItem))
			{
				drained.Add(drainedItem);
			}
			peer.ReplayBytes = 0;
			// ключ схлопывания — один раз на кадр: FlushReplay периодичен (0.25 с) и
			// перекладывает весь непустой бэклог на каждом вызове, а без кэша второй
			// проход парсил бы тот же json заново — до 2×MaxReplayPerPeer повторных
			// мини-парсов с аллокациями (Substring/Trim/строка-ключ) каждые 0.25 с
			var keys = new string[drained.Count];
			var lastByKey = new Dictionary<string, int>();
			for (int d = 0; d < drained.Count; d++)
			{
				string collapseKey = CollapsibleKey(drained[d]);
				keys[d] = collapseKey;
				if (collapseKey != null)
				{
					lastByKey[collapseKey] = d;
				}
			}
			for (int r = 0; r < drained.Count; r++)
			{
				string keepKey = keys[r];
				if (keepKey == null || lastByKey[keepKey] == r)
				{
					peer.Replay.Enqueue(drained[r]);
					peer.ReplayBytes += ReplayCost(drained[r]);
				}
			}
		}
		int i;
		for (i = 0; i < maxPerFlush; i++)
		{
			string queuedJson;
			lock (peer.ReplayGate)
			{
				if (!peer.Replay.TryDequeue(out queuedJson))
				{
					break;
				}
				peer.ReplayBytes = Math.Max(0, peer.ReplayBytes - ReplayCost(queuedJson));
			}
			send(queuedJson, peerKey);
		}
		return i;
	}

	public static bool HasReplayRemaining(int peerKey)
	{
		var peer = Find(peerKey);
		if (peer != null)
		{
			return peer.Replay.Count > 0;
		}
		return false;
	}

	public static int DropReplay(int peerKey)
	{
		var peer = Find(peerKey);
		if (peer == null)
		{
			return 0;
		}
		int dropped = 0;
		lock (peer.ReplayGate)
		{
			while (peer.Replay.TryDequeue(out string discarded))
			{
				dropped++;
			}
			peer.ReplayBytes = 0;
		}
		return dropped;
	}

	public static List<int> OverflowedPeers()
	{
		lock (Gate)
		{
			return (from kv in Peers
					where kv.Value.ReplayOverflow
					select kv.Key).ToList();
		}
	}

	public static void Clear()
	{
		lock (Gate)
		{
			Peers.Clear();
			IntentionalPeerKeys.Clear();
		}
	}

	/// <summary>Recovering-пир сохраняет запись (replay-очередь, CompanyGuid,
	/// ClientSaveHash) на окно реконнекта; свипается по дедлайну.</summary>
	public static void KeepForRecovery(int peerKey, int timeoutMs, string recoveryKey = null)
	{
		lock (Gate)
		{
			if (Peers.TryGetValue(peerKey, out var peer))
			{
				peer.RecoveringUntil = MonotonicMs() + timeoutMs;
				peer.RecoveryKey = recoveryKey ?? "";
			}
		}
	}

	// Environment.TickCount — 32 бита с переносом через ~24.9 сут (TickCount64 в
	// net48 нет): дедлайн реконнекта мог истечь мгновенно или висеть сутками —
	// призрак пира с replay-очередью или потерянное окно реконнекта. Stopwatch —
	// монотонный 64-битный источник; в мс, чтобы семантика RecoveringUntil (мс) не менялась
	private static long MonotonicMs()
	{
		return Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;
	}

	/// <summary>Число незагрузившихся пиров (семантика возврата Remove) — без удаления.</summary>
	public static int NonReadyCount()
	{
		lock (Gate)
		{
			return Peers.Count(kv => kv.Value.Phase != HostPeerPhase.Ready);
		}
	}

	public static void SweepExpiredRecovery()
	{
		long now = MonotonicMs();
		List<int> expired = null;
		lock (Gate)
		{
			foreach (var peer in Peers)
			{
				if (peer.Value.RecoveringUntil > 0 && now >= peer.Value.RecoveringUntil)
				{
					(expired ??= new List<int>()).Add(peer.Key);
				}
			}
			if (expired == null)
			{
				return;
			}
			for (int i = 0; i < expired.Count; i++)
			{
				RemovePeerLocked(expired[i]);
			}
		}
		// PlayerRegistry — ВНЕ лока Gate: у него свой. Раньше запись «восстанавливается»
		// снималась только в ModEntry.OnJoinPeerDisconnected, то есть в ветке НЕ
		// recovering; по истечении окна из Peers запись уходила, а из ростера хоста
		// оставалась навсегда — призрак в PlayersSync всех клиентов, SendToPeerKey
		// в пустоту и пинг мёртвого пира каждые 2 с до конца сессии.
		for (int i = 0; i < expired.Count; i++)
		{
			PlayerRegistry.HostRemovePeer(expired[i]);
			OperationStreams.ForgetPeer(expired[i]);
			MpLog.Info($"RECOVERY-EXPIRED: peer {expired[i]} не вернулся в окно — убран из ростера");
		}
	}
}
