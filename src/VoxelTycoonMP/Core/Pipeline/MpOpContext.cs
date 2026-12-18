using System;
using System.Collections.Generic;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Контекст применяемой операции: кто её автор, чем она закончилась (отклонена, отложена, применена частично).
public static class MpOpContext
{
	public static long CurrentOpSeq;

	public static int ActorPeerKey;

	public static int ActorPlayerId;

	private static string ActorNonce;

	public static bool RejectedThisOp;

	public static string RejectReason;

	private static long AssignedWorldSeq;

	public static bool ApplyDeferred;

	public static string DeferReason;

	private static readonly HashSet<string> _plannedTouched = new();

	private static readonly HashSet<string> _actualTouched = new();

	// «Операция открыта» для NoteTouched: плановый набор задан (SetPlannedTouched)
	// и операция ещё не закрыта EndOp. На клиенте не взводится никогда — применение
	// снапшотов VersionSync и расписаний из RouteSyncMsg идёт вне конвейера хоста
	private static bool _plannedTouchedArmed;

	public static bool PartialApply;

	public static string PartialReason;

	public static BuildingRefDto[] DeferMissingRefs;

	public static DependencyRegistry.DepKind[] DeferDepKinds;

	public static int[] DeferDepConnections;

	// Набор отдаётся без копии (сознательно): валиден до SetPlannedTouched следующей
	// операции — BumpAll зовётся по нему и ПОСЛЕ EndOp (контракт выживания — см. EndOp)
	public static HashSet<string> ActualTouched => _actualTouched;

	public static void SetPlannedTouched(IEnumerable<string> keys)
	{
		_plannedTouched.Clear();
		_actualTouched.Clear();
		_plannedTouchedArmed = keys != null;
		if (keys == null)
		{
			return;
		}
		foreach (string key in keys)
		{
			_plannedTouched.Add(key);
		}
	}

	public static CompanyRecord ActorCompany()
	{
		try
		{
			if (ActorPeerKey != 0)
			{
				var peer = HostPeerRegistry.Find(ActorPeerKey);
				if (peer != null && !string.IsNullOrEmpty(peer.CompanyGuid))
				{
					return CompanyRegistry.ByGuid(peer.CompanyGuid);
				}
				// пир не найден (ушёл/гонка): fail-closed — null, а не тихое MainRecord,
				// иначе операция ушедшего игрока атрибутируется компании хоста
				MpLog.Dbg($"ActorCompany: peer {ActorPeerKey} not found — fail-closed");
				return null;
			}
			// ActorPeerKey==0 с чужим nonce = повторное применение отложенной операции
			// игрока, чей пир уже ушёл: тоже fail-closed
			if (!string.IsNullOrEmpty(ActorNonce))
			{
				MpLog.Dbg("ActorCompany: foreign nonce without peer — fail-closed");
				return null;
			}
			return CompanyRegistry.MainRecord;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ActorCompany failed: {ex.Message}");
			return null;
		}
	}

	// Действует только при открытой операции (плановый набор взведён): без него
	// (клиентский apply снапшотов/расписаний, краш-реплей) ложный PartialApply
	// «вне планового набора» резолвился бы в Failed, а фактический набор,
	// который на клиенте никто не читает, копился без очистки
	public static void NoteTouched(string key)
	{
		if (string.IsNullOrEmpty(key) || !_plannedTouchedArmed)
		{
			return;
		}
		_actualTouched.Add(key);
		if (!_plannedTouched.Contains(key))
		{
			PartialApply = true;
			PartialReason = $"изменение вне планового набора: {key}";
		}
	}

	public static void BeginOp(long opSeq, int peerKey, int playerId, string nonce, long assignedWorldSeq)
	{
		CurrentOpSeq = opSeq;
		ActorPeerKey = peerKey;
		ActorPlayerId = playerId;
		ActorNonce = nonce;
		AssignedWorldSeq = assignedWorldSeq;
		RejectedThisOp = false;
		RejectReason = null;
		PartialApply = false;
		PartialReason = null;
		ApplyDeferred = false;
		DeferReason = null;
		// Defer*-массивы обнуляются и здесь, как в BeginApply(): любой Begin* открывает
		// операцию с чистым исходом — исход прошлой операции жил только до первого
		// Begin* после её EndOp (контракт выживания исхода — см. EndOp)
		DeferMissingRefs = null;
		DeferDepKinds = null;
		DeferDepConnections = null;
	}

	public static void BeginApply()
	{
		RejectedThisOp = false;
		RejectReason = null;
		ApplyDeferred = false;
		DeferReason = null;
		DeferMissingRefs = null;
		DeferDepKinds = null;
		DeferDepConnections = null;
		PartialApply = false;
		PartialReason = null;
	}

	/// <summary>Повторное применение отложенной операции: контекст актора
	/// восстанавливается ИЗ сообщения, а не остаётся от предыдущей операции
	/// (раньше BeginApply() не трогал ActorPeerKey/ActorPlayerId/ActorNonce —
	/// протухший контекст атрибутировал операцию чужому игроку).</summary>
	public static void BeginApply(NetMessage msg)
	{
		BeginApply();
		if (msg == null)
		{
			return;
		}
		CurrentOpSeq = msg.OpSeq;
		ActorPlayerId = msg.ActorPlayerId;
		ActorNonce = msg.JoinNonce;
		AssignedWorldSeq = msg.WorldSeq;
		var peer = HostPeerRegistry.FindByNonce(msg.JoinNonce);
		ActorPeerKey = peer?.PeerKey ?? 0;
	}

	public static void NotePartialApply(string reason)
	{
		PartialApply = true;
		PartialReason = reason;
	}

	public static ApplyResult ResolveResult(bool handledOk)
	{
		if (!handledOk || PartialApply)
		{
			return ApplyResult.Failed;
		}
		if (ApplyDeferred)
		{
			return ApplyResult.Deferred;
		}
		if (RejectedThisOp)
		{
			return ApplyResult.Rejected;
		}
		return ApplyResult.Applied;
	}

	public static void DeferApply(string reason)
	{
		ApplyDeferred = true;
		DeferReason = reason;
		DeferMissingRefs = null;
		DeferDepKinds = null;
		DeferDepConnections = null;
	}

	public static void DeferApply(string reason, BuildingRefDto[] missingRefs)
	{
		ApplyDeferred = true;
		DeferReason = reason;
		DeferMissingRefs = missingRefs;
		DeferDepKinds = null;
		DeferDepConnections = null;
	}

	public static void DeferApply(string reason, BuildingRefDto[] missingRefs, DependencyRegistry.DepKind[] kinds, int[] connectionIndexes)
	{
		ApplyDeferred = true;
		DeferReason = reason;
		DeferMissingRefs = missingRefs;
		DeferDepKinds = kinds;
		DeferDepConnections = connectionIndexes;
	}

	/// <summary>Синоним Reject с пути применения: у применителей (BuildApply/Intents/
	/// TerrainSync и др.) исторически закрепилось второе имя той же операции.
	/// Делегирует Reject — поведение задаётся одним телом, копии не расходятся.</summary>
	public static void RejectApply(string reason)
	{
		Reject(reason);
	}

	public static void Reject(string reason)
	{
		RejectedThisOp = true;
		RejectReason = reason;
	}

	/// <summary>Сбой ЧАСТИ операции в пути применения: громкий лог + «применена частично».
	/// Прежний паттерн «поймал, написал в отладочный лог, вернулся как ни в чём не бывало»
	/// оставлял операцию APPLIED при недоначисленном мире — расхождение молчало.
	/// reasonId — существующий id из MpStrings._reasonIdToKey (обычно apply_error),
	/// деталь исключения доедет до игрока как {0} перевода.</summary>
	public static void Fail(string reasonId, string where, Exception ex)
	{
		MpLog.Error($"{where} failed: {ex.Message}");
		NotePartialApply($"{reasonId}: {ex.Message}");
	}

	/// <summary>Закрыть операцию: обнуляет актора и ФЛАГИ исхода. Сам исход —
	/// RejectReason/PartialReason/DeferReason, Defer*-массивы и наборы touched —
	/// сознательно переживает EndOp: вызывающие читают его сразу ПОСЛЕ закрытия
	/// (reason для ack и MpTaint-сообщения — CompleteHostOperation; BumpAll по
	/// ActualTouched — deferred-ретрай). Контракт: исход прошлой операции валиден
	/// ровно до первого Begin*/SetPlannedTouched СЛЕДУЮЩЕЙ операции — открывать
	/// новую между EndOp и чтением исхода нельзя, она затрёт его.</summary>
	public static void EndOp()
	{
		CurrentOpSeq = 0;
		ActorPeerKey = 0;
		ActorPlayerId = 0;
		ActorNonce = null;
		RejectedThisOp = false;
		PartialApply = false;
		ApplyDeferred = false;
		// операция закрыта — NoteTouched вне окна SetPlannedTouched..EndOp не действует
		_plannedTouchedArmed = false;
	}

	public static void Tag(NetMessage msg)
	{
		if (CurrentOpSeq != 0)
		{
			msg.OpSeq = CurrentOpSeq;
			msg.ActorPlayerId = ActorPlayerId;
			msg.WorldSeq = AssignedWorldSeq;
			msg.JoinNonce = ActorNonce;
		}
	}
}
