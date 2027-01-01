using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Хост: поток команд каждого игрока — порядок, защита от повторов, исход каждой операции.
public static class OperationStreams
{
	public enum Verdict
	{
		Proceed,
		DuplicateApplied,
		DuplicateRejected,
		DuplicatePending,
		ContentMismatch,
		NoStream,
		NoRecord,
		DuplicateStale
	}

	private sealed class OpRec
	{
		public string Hash;

		public byte Outcome;

		public bool Deferred;

		public long WorldSeq;

		public int ReasonId;
	}

	private sealed class StreamRec
	{
		public string Nonce;

		public int PlayerId;

		public ulong OwnerSteamId;

		public string OwnerGuid = "";

		public long Prefix;

		public readonly Dictionary<long, OpRec> Ops = new();
	}

	private static readonly object _gate = new();

	private static readonly Dictionary<int, StreamRec> _peerStream = new();

	private static readonly Dictionary<string, StreamRec> _byNonce = new();

	private static int _nextPlayerId = 1;

	private static long _worldSeq;

	private const int MaxJoinNonceLength = 128;

	private const int PruneAbove = 1024;

	// на столько команд позже пропавшую уже не повторят
	private const int AbandonedAfter = 400;

	public static long WorldSeq
	{
		get
		{
			lock (_gate)
			{
				return _worldSeq;
			}
		}
	}

	public static void OnWorldStarted()
	{
		lock (_gate)
		{
			_peerStream.Clear();
			_byNonce.Clear();
			// новый мир не наследует счётчики предыдущего — раньше _worldSeq
			// и _nextPlayerId переживали смену мира: мировой номер
			// продолжал нумерацию чужой сессии. BaseWorldSeq сейва поднимет
			// SeedWorldSeq сразу после (ApplyOnGameStarted), порядок корректен
			_worldSeq = 0;
			_nextPlayerId = 1;
		}
	}

	// W-01: EndHosting(worldSwitch:false) остаётся в том же мире — убираем
	// только per-session потоки/пиров, но сохраняем монотонные PlayerId и
	// WorldSeq (они входят в event-id с EconomyRouter.RecentIds).
	public static void ClearSessionPeersPreservingIdentity()
	{
		lock (_gate)
		{
			_peerStream.Clear();
			_byNonce.Clear();
		}
	}

	public static bool RegisterPeer(int peerKey, string nonce, ulong ownerSteamId = 0, string ownerGuid = null)
	{
		if (peerKey == 0 || string.IsNullOrEmpty(nonce) || nonce.Length > MaxJoinNonceLength)
		{
			return false;
		}
		ownerGuid ??= "";
		lock (_gate)
		{
			if (_byNonce.TryGetValue(nonce, out var stream))
			{
				if (!TryAdoptExistingStreamLocked(peerKey, stream, ownerSteamId, ownerGuid))
				{
					return false;
				}
			}
			else
			{
				RemoveDeadStreamsOfSameOwnerLocked(peerKey, null, ownerSteamId, ownerGuid);
				stream = new StreamRec
				{
					Nonce = nonce,
					PlayerId = _nextPlayerId++,
					OwnerSteamId = ownerSteamId,
					OwnerGuid = ownerGuid
				};
				_byNonce[nonce] = stream;
				MpLog.Info($"OPSTREAM peer {peerKey} opens new stream: player {stream.PlayerId}");
			}
			// смена nonce живым пиром (rejoin) осиротила прежний поток: Resolve
			// с его nonce теперь падает в поток peerKey (владелец сменился), а клиент
			// старый nonce не пришлёт — ClientJoinNonce перегенерируется на каждой
			// попытке входа. Без снятия из _byNonce его Ops висят до конца сессии —
			// тот же рост, против которого ForgetPeer на дисконнекте
			_peerStream.TryGetValue(peerKey, out var previous);
			_peerStream[peerKey] = stream;
			if (previous != null && previous != stream)
			{
				DropPreviousStreamLocked(peerKey, previous);
			}
			RemoveDeadStreamsOfSameOwnerLocked(peerKey, stream, ownerSteamId, ownerGuid);
			return true;
		}
	}

	private static bool TryAdoptExistingStreamLocked(int peerKey, StreamRec stream, ulong ownerSteamId, string ownerGuid)
	{
		if (!SameStreamOwner(stream, ownerSteamId, ownerGuid))
		{
			MpLog.Error(
				$"OPSTREAM peer {peerKey} tried to resume stream of player {stream.PlayerId} with foreign identity — denied");
			return false;
		}
		if (stream.OwnerSteamId == 0 && string.IsNullOrEmpty(stream.OwnerGuid)
			&& (ownerSteamId != 0 || ownerGuid.Length != 0))
		{
			stream.OwnerSteamId = ownerSteamId;
			stream.OwnerGuid = ownerGuid;
		}
		bool ownedByLivePeer = false;
		List<int> deadPeers = null;
		foreach (var entry in _peerStream)
		{
			if (entry.Value != stream || entry.Key == peerKey)
			{
				continue;
			}
			if (!NetSession.HasPeer(entry.Key))
			{
				(deadPeers ??= new List<int>()).Add(entry.Key);
			}
			else
			{
				ownedByLivePeer = true;
			}
		}
		if (deadPeers != null)
		{
			for (int i = 0; i < deadPeers.Count; i++)
			{
				_peerStream.Remove(deadPeers[i]);
			}
		}
		if (ownedByLivePeer)
		{
			MpLog.Error(
				$"OPSTREAM peer {peerKey} tried to resume stream of player {stream.PlayerId} owned by ANOTHER live peer — denied");
			return false;
		}
		MpLog.Info(
			$"OPSTREAM peer {peerKey} resumes stream of player {stream.PlayerId} (ops={stream.Ops.Count}, prefix={stream.Prefix})");
		return true;
	}

	public static void RebindOwner(int peerKey, ulong ownerSteamId, string ownerGuid)
	{
		lock (_gate)
		{
			if (_peerStream.TryGetValue(peerKey, out var stream) && stream != null)
			{
				stream.OwnerSteamId = ownerSteamId;
				stream.OwnerGuid = ownerGuid ?? "";
			}
		}
	}

	private static void DropPreviousStreamLocked(int peerKey, StreamRec previous)
	{
		bool keptByOtherPeer = false;
		foreach (var entry in _peerStream)
		{
			if (entry.Value == previous)
			{
				keptByOtherPeer = true;
				break;
			}
		}
		if (keptByOtherPeer)
		{
			return;
		}
		_byNonce.Remove(previous.Nonce);
		MpLog.Info(
			$"OPSTREAM peer {peerKey} nonce change: orphaned stream of player {previous.PlayerId} dropped (ops={previous.Ops.Count})");
	}

	private static bool SameStreamOwner(StreamRec stream, ulong ownerSteamId, string ownerGuid)
	{
		if (stream.OwnerSteamId != 0)
		{
			return ownerSteamId == stream.OwnerSteamId;
		}
		if (!string.IsNullOrEmpty(stream.OwnerGuid))
		{
			return string.Equals(stream.OwnerGuid, ownerGuid ?? "", StringComparison.Ordinal);
		}
		return ownerSteamId == 0 && string.IsNullOrEmpty(ownerGuid);
	}

	private static void RemoveDeadStreamsOfSameOwnerLocked(int newPeerKey, StreamRec keep, ulong ownerSteamId, string ownerGuid)
	{
		if (ownerSteamId == 0 && string.IsNullOrEmpty(ownerGuid))
		{
			return;
		}
		List<int> deadKeys = null;
		foreach (var entry in _peerStream)
		{
			if (entry.Key == newPeerKey || entry.Value == null || entry.Value == keep)
			{
				continue;
			}
			if (!SameStreamOwner(entry.Value, ownerSteamId, ownerGuid) || NetSession.HasPeer(entry.Key))
			{
				continue;
			}
			(deadKeys ??= new List<int>()).Add(entry.Key);
		}
		if (deadKeys == null)
		{
			return;
		}
		for (int i = 0; i < deadKeys.Count; i++)
		{
			StreamRec orphan = _peerStream[deadKeys[i]];
			_peerStream.Remove(deadKeys[i]);
			bool stillUsed = false;
			foreach (var entry in _peerStream)
			{
				if (entry.Value == orphan)
				{
					stillUsed = true;
					break;
				}
			}
			if (!stillUsed)
			{
				_byNonce.Remove(orphan.Nonce);
				MpLog.Info(
					$"OPSTREAM dead same-owner stream of player {orphan.PlayerId} dropped (peer {deadKeys[i]}, ops={orphan.Ops.Count})");
			}
		}
	}

	public static Verdict Begin(int peerKey, string nonce, long opSeq, string contentHash, out long opWorldSeq)
	{
		opWorldSeq = 0;
		if (opSeq < 1 || contentHash == null)
		{
			return Verdict.NoStream;
		}
		lock (_gate)
		{
			var stream = Resolve(peerKey, nonce);
			if (stream == null)
			{
				return Verdict.NoStream;
			}
			if (stream.Ops.TryGetValue(opSeq, out var op))
			{
				if (!string.Equals(op.Hash, contentHash, StringComparison.Ordinal))
				{
					return Verdict.ContentMismatch;
				}
				opWorldSeq = op.WorldSeq;
				switch (op.Outcome)
				{
					case 1:
						return Verdict.DuplicateApplied;
					case 2:
					case 4:
						return Verdict.DuplicateRejected;
					case 3:
						return Verdict.DuplicateStale;
					default:
						return Verdict.DuplicatePending;
				}
			}
			// expectedWorldSeq-арбитраж удалён как мёртвый — клиенты всегда
			// отправляли 0 (WrapCommand обнулял), ветка была недостижима с момента
			// появления needs-refresh по ObjectVersions, который закрывает ту же
			// задачу (конфликт версий → код 6 + VersionSync) лучше. Verdict.StaleVersion
			// удалён вместе с веткой (мёртвое значение — его не возвращал никто),
			// DuplicateStale остаётся — живёт через Outcome=3 записей
			if (opSeq <= stream.Prefix)
			{
				// обычное дело для очень позднего повтора: его запись уже убрана. Второй раз команда не исполняется
				MpLog.Info($"OPSTREAM: seq={opSeq} is older than the kept history (prefix={stream.Prefix}), not applied");
				return Verdict.NoRecord;
			}
			stream.Ops[opSeq] = new OpRec
			{
				Hash = contentHash,
				Outcome = 0,
				WorldSeq = 0
			};
			return Verdict.Proceed;
		}
	}

	public static void ForgetOp(int peerKey, string nonce, long opSeq)
	{
		lock (_gate)
		{
			Resolve(peerKey, nonce)?.Ops.Remove(opSeq);
		}
	}

	public static void Complete(int peerKey, string nonce, long opSeq, bool applied, out long worldSeq, int reasonId = 0)
	{
		worldSeq = 0;
		lock (_gate)
		{
			var stream = Resolve(peerKey, nonce);
			if (stream == null)
			{
				worldSeq = _worldSeq;
				return;
			}
			if (stream.Ops.TryGetValue(opSeq, out var opRec))
			{
				// терминальная запись неизменна: повторный Complete не двигает
				// _worldSeq и не перезаписывает исход/мировой номер. Раньше защита
				// Outcome == 0 была только у ветки !applied — безусловный applied
				// задваивал мировой номер и переписывал Outcome у отказа/истечения
				if (opRec.Outcome == 0)
				{
					if (applied)
					{
						_worldSeq++;
						opRec.WorldSeq = _worldSeq;
						opRec.Outcome = 1;
					}
					else
					{
						opRec.Outcome = 2;
						opRec.WorldSeq = 0;
						opRec.ReasonId = reasonId;
					}
				}
			}
			else
			{
				stream.Ops[opSeq] = new OpRec
				{
					Hash = "<completed-without-begin>",
					Outcome = (byte)(applied ? 1 : 2),
					WorldSeq = !applied ? 0 : (++_worldSeq),
					ReasonId = !applied ? reasonId : 0
				};
			}
			worldSeq = stream.Ops.TryGetValue(opSeq, out var recorded) ? recorded.WorldSeq : 0;
			if (worldSeq == 0)
			{
				worldSeq = _worldSeq;
			}
			try
			{
				PruneLocked(stream);
			}
			catch (Exception ex)
			{
				// исход уже записан: сбой уборки, вылетев наружу, заставил бы откатить выполненную команду
				MpLog.Error($"OPSTREAM player={stream.PlayerId}: cleanup after seq={opSeq} failed: {ex}");
			}
		}
	}

	// Номер, которого хост так и не дождался: гость бросил команду, когда кончились повторы со свежими версиями, или
	// её отклонили до записи. Начало учёта стояло на нём вечно, старые записи не убирались, и поток рос до закрытия
	private static void SkipAbandonedNumbers(StreamRec stream)
	{
		if (stream.Ops.Count <= PruneAbove)
		{
			return;
		}
		long newest = 0;
		long oldestOpen = long.MaxValue;
		foreach (var op in stream.Ops)
		{
			newest = Math.Max(newest, op.Key);
			if (op.Value.Outcome == 0)
			{
				oldestOpen = Math.Min(oldestOpen, op.Key);
			}
		}
		long upTo = Math.Min(newest - AbandonedAfter, oldestOpen - 1);
		if (upTo > stream.Prefix)
		{
			MpLog.Info($"OPSTREAM player={stream.PlayerId}: seq={stream.Prefix + 1} never came, moving on to {upTo}");
			stream.Prefix = upTo;
			AdvancePrefix(stream);
		}
	}

	private static void PruneLocked(StreamRec stream)
	{
		AdvancePrefix(stream);
		SkipAbandonedNumbers(stream);
		// точечная эвикция терминальных записей под префиксом — словарь
		// рос всю сессию и на 100к закрывался как «runaway».
		// Окно 512 за префиксом (GetSummary читает 128)
		long pruneBelow = stream.Prefix - 512;
		if (pruneBelow > 0 && stream.Ops.Count > PruneAbove)
		{
			List<long> pruneKeys = null;
			foreach (var op in stream.Ops)
			{
				if (op.Key <= pruneBelow && op.Value.Outcome != 0)
				{
					(pruneKeys ??= new List<long>()).Add(op.Key);
				}
			}
			if (pruneKeys != null)
			{
				for (int i = 0; i < pruneKeys.Count; i++)
				{
					stream.Ops.Remove(pruneKeys[i]);
				}
			}
		}
		if (stream.Ops.Count <= 100000)
		{
			return;
		}
		MpLog.Error($"OPSTREAM runaway stream player={stream.PlayerId} ops={stream.Ops.Count} — closing");
		_byNonce.Remove(stream.Nonce);
		List<int> boundPeers = null;
		foreach (var entry in _peerStream)
		{
			if (entry.Value == stream)
			{
				boundPeers ??= new List<int>();
				boundPeers.Add(entry.Key);
			}
		}
		if (boundPeers == null)
		{
			return;
		}
		foreach (int boundKey in boundPeers)
		{
			_peerStream.Remove(boundKey);
		}
	}

	public static int ReasonOf(int peerKey, string nonce, long opSeq)
	{
		lock (_gate)
		{
			var stream = Resolve(peerKey, nonce);
			return (stream != null && stream.Ops.TryGetValue(opSeq, out var op)) ? op.ReasonId : 0;
		}
	}

	public static void Defer(int peerKey, string nonce, long opSeq)
	{
		lock (_gate)
		{
			var stream = Resolve(peerKey, nonce);
			if (stream != null && stream.Ops.TryGetValue(opSeq, out var op) && op.Outcome == 0)
			{
				op.Deferred = true;
			}
		}
	}

	public static bool RetryDeferred(int peerKey, string nonce, long opSeq, string contentHash)
	{
		lock (_gate)
		{
			var stream = Resolve(peerKey, nonce);
			if (stream == null || !stream.Ops.TryGetValue(opSeq, out var op) || !op.Deferred || op.Outcome != 0)
			{
				return false;
			}
			if (!string.Equals(op.Hash, contentHash, StringComparison.Ordinal))
			{
				return false;
			}
			op.Deferred = false;
			return true;
		}
	}

	public static bool IsDeferred(int peerKey, string nonce, long opSeq)
	{
		lock (_gate)
		{
			var stream = Resolve(peerKey, nonce);
			return stream != null && stream.Ops.TryGetValue(opSeq, out var op) && op.Deferred && op.Outcome == 0;
		}
	}

	public static void CompleteExpired(int peerKey, string nonce, long opSeq)
	{
		lock (_gate)
		{
			var stream = Resolve(peerKey, nonce);
			if (stream != null && stream.Ops.TryGetValue(opSeq, out var op) && op.Outcome == 0)
			{
				op.Deferred = false;
				op.Outcome = 4;
				op.WorldSeq = 0;
				AdvancePrefix(stream);
			}
		}
	}

	/// <summary>Подключение, которому поток принадлежит сейчас: после переподключения гостя оно другое.
	/// Потока нет — прежнее.</summary>
	public static int PeerOf(string nonce, int peerKey)
	{
		lock (_gate)
		{
			if (!string.IsNullOrEmpty(nonce) && _byNonce.TryGetValue(nonce, out var stream))
			{
				foreach (var entry in _peerStream)
				{
					if (ReferenceEquals(entry.Value, stream))
					{
						return entry.Key;
					}
				}
			}
			return peerKey;
		}
	}

	public static bool HasStream(string nonce)
	{
		lock (_gate)
		{
			return !string.IsNullOrEmpty(nonce) && _byNonce.ContainsKey(nonce);
		}
	}

	/// <summary>Канонический nonce потока, привязанного к пиру (null — потока нет).</summary>
	public static string NonceOfPeer(int peerKey)
	{
		lock (_gate)
		{
			return peerKey != 0 && _peerStream.TryGetValue(peerKey, out var stream) && stream != null ? stream.Nonce : null;
		}
	}

	/// <summary>true — nonce принадлежит потоку, который зарегистрирован за этим пиром.
	/// VT205-06: nonce публичен (уходит в broadcast), поэтому привязка потока к пиру —
	/// единственный доверенный признак владельца.</summary>
	public static bool IsNonceOfPeer(int peerKey, string nonce)
	{
		if (peerKey == 0 || string.IsNullOrEmpty(nonce))
		{
			return false;
		}
		lock (_gate)
		{
			return _byNonce.TryGetValue(nonce, out var byNonce)
				&& _peerStream.TryGetValue(peerKey, out var own)
				&& ReferenceEquals(byNonce, own);
		}
	}

	public static void GetSummary(int peerKey, string nonce, List<long> seqs, List<byte> outcomes, List<long> worldSeqs)
	{
		lock (_gate)
		{
			// VT205-06: сводка отдаётся только владельцу потока. Чужой nonce (даже
			// дословно переданный) не должен открывать 128 последних исходов жертвы:
			// stream обязан быть потоком, привязанным к peerKey.
			if (peerKey == 0 || string.IsNullOrEmpty(nonce) || !_byNonce.TryGetValue(nonce, out var stream)
				|| !_peerStream.TryGetValue(peerKey, out var own) || !ReferenceEquals(own, stream))
			{
				return;
			}
			List<long> recentOps = null;
			foreach (var op in stream.Ops)
			{
				if (op.Value.Outcome != 0)
				{
					recentOps ??= new List<long>();
					recentOps.Add(op.Key);
				}
			}
			if (recentOps != null)
			{
				recentOps.Sort();
				// окно 128 (было 32): при потере связки >32 операций хвост навсегда
				// оставался Unknown — клиентские записи не разрешались ничем
				int tailCount = Math.Min(recentOps.Count, 128);
				for (int i = recentOps.Count - tailCount; i < recentOps.Count; i++)
				{
					var opRec = stream.Ops[recentOps[i]];
					seqs.Add(recentOps[i]);
					outcomes.Add(opRec.Outcome);
					worldSeqs.Add(opRec.WorldSeq);
				}
			}
		}
	}

	public static int PlayerIdOf(int peerKey)
	{
		lock (_gate)
		{
			return _peerStream.TryGetValue(peerKey, out var stream) ? stream.PlayerId : 0;
		}
	}

	public static bool IsCommand(MsgType type)
	{
		return NetSession.IsCommandType(type);
	}

	private static StreamRec Resolve(int peerKey, string nonce)
	{
		// VT205-06: fail-closed. nonce — ключ потока, поток привязан к пиру, который
		// его зарегистрировал. Раньше чужой/неизвестный/пустой nonce молча падал в
		// «собственный поток» отправителя: любой пир мог начать/завершить операцию
		// под nonce жертвы (поддельное world-подтверждение чужого pending K и чтение
		// её сводки). Возвращаем null, если nonce не является nonce'ом ИМЕННО этого
		// пира; пустой nonce командой тоже больше ничего не открывает.
		if (peerKey == 0 || string.IsNullOrEmpty(nonce))
		{
			return null;
		}
		if (!_byNonce.TryGetValue(nonce, out var byNonce))
		{
			MpLog.Info($"OPSTREAM: peer {peerKey} прислал неизвестный nonce — отказ (fail-closed)");
			return null;
		}
		if (!_peerStream.TryGetValue(peerKey, out var own) || !ReferenceEquals(own, byNonce))
		{
			MpLog.Info($"OPSTREAM: peer {peerKey} прислал чужой nonce — отказ (fail-closed)");
			return null;
		}
		return byNonce;
	}

	private static void AdvancePrefix(StreamRec stream)
	{
		while (stream.Ops.TryGetValue(stream.Prefix + 1, out var op) && op.Outcome != 0)
		{
			stream.Prefix++;
		}
	}

	public static void SeedWorldSeq(long savedSeq)
	{
		lock (_gate)
		{
			if (savedSeq > _worldSeq)
			{
				_worldSeq = savedSeq;
				MpLog.Info($"OPSTREAM world seq seeded from checkpoint: {_worldSeq}");
			}
		}
	}

	public static void BumpWorldSeq()
	{
		lock (_gate)
		{
			_worldSeq++;
		}
	}

	public static string HashOf(string json)
	{
		if (json == null)
		{
			return "<null>";
		}
		// дедуп-хэш содержимого команды. Был FNV-1a-64 по UTF-16 кодовым единицам —
		// не-криптографический: намеренно построенная коллизия заставляла Begin
		// считать разные команды одинаковыми (DuplicateApplied — вторая молча не
		// исполнялась, отправителю приходил «успех» первой). SHA-256 закрывает и
		// случайные, и построенные коллизии. По сети хэш не ходит — оба вызова на
		// хосте над одним и тем же json (BeginHostOperation и очередь отложенных),
		// поэтому смена алгоритма не меняет протокол; цена крипто-хэша на команду
		// незаметна рядом с JSON-парсингом в Handle
		using (var sha = SHA256.Create())
		{
			return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(json))).Replace("-", string.Empty);
		}
	}

	public static int PendingCommandCount()
	{
		// под _gate, как все остальные обращения к _peerStream: RegisterPeer вызывается
		// и с pump-потока, и с главного, поэтому перечисление без лока рвало словарь
		// (та же оговорка, что в HostPeerRegistry.AllPeerKeys)
		int total = 0;
		lock (_gate)
		{
			foreach (var pair in _peerStream)
			{
				var stream = pair.Value;
				if (stream == null)
				{
					continue;
				}
				foreach (var op in stream.Ops)
				{
					if (op.Value.Outcome == 0)
					{
						total++;
					}
				}
			}
		}
		return total;
	}

	/// <summary>Забыть поток операций ушедшего/заменённого пира. Иначе на длинной
	/// сессии _peerStream и _byNonce растут на каждом JoinNonce: каждый оставленный
	/// StreamRec тянет свой Dictionary&lt;long, OpRec&gt;, а эвикция в Complete для
	/// него больше никогда не запускается (срабатывает только при Ops.Count &gt; 1024).</summary>
	/// <returns>Число записей, снятых вместе с потоком; 0, если поток сохранён
	/// другим привязанным пиром.</returns>
	public static int ForgetPeer(int peerKey)
	{
		lock (_gate)
		{
			if (!_peerStream.TryGetValue(peerKey, out var stream) || stream == null)
			{
				return 0;
			}
			_peerStream.Remove(peerKey);
			// _byNonce держит ту же запись: если её держит ещё живой пир — не убираем,
			// иначе отложенные операции этого игрока потеряли бы поток
			foreach (var entry in _peerStream)
			{
				if (entry.Value == stream)
				{
					// поток жив — записи не сняты, возвращаем 0, чтобы вызывающий
					// не считал их снятыми («N записей потока снято» в логе хоста)
					MpLog.Info(
						$"OPSTREAM peer {peerKey} detached; stream of player {stream.PlayerId} kept by another peer (ops={stream.Ops.Count})");
					return 0;
				}
			}
			_byNonce.Remove(stream.Nonce);
			return stream.Ops.Count;
		}
	}
}
