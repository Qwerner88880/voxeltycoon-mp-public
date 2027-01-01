using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Клиент: отправленные команды, по которым ещё нет ответа хоста, — ожидание, таймаут, запрос исхода.
public static class PendingCommands
{
	public enum State
	{
		Sent,
		Acknowledged,
		Applied,
		Rejected,
		Unknown
	}

	public sealed class Entry
	{
		public long OpSeq;

		public MsgType Kind;

		public State State;

		public float SentAt;

		public float ResolvedAt;

		public int ResultCode = -1;

		public string Json;

		public int Retries;

		public bool RttSampled;

		public long AppliedWorldSeq;
	}

	private static readonly object _gate = new();

	// Команды принадлежат загруженному миру. После обрыва гость получает мир заново и считает команды
	// с единицы, а хост прежний поток забыл: исход старой команды узнать уже не у кого.
	// Конец сетевой игры без смены мира — то же самое
	private sealed class Journal
	{
		public readonly Dictionary<long, Entry> Pending = new();

		public readonly Dictionary<string, long> AppliedBuildKeys = new();
	}

	private static readonly WorldSessionData<Journal> World = new(_gate);

	private static Dictionary<long, Entry> Pending => World.Current.Pending;

	/// <summary>Команды, по которым ещё нет ответа хоста.</summary>
	internal static int WaitingCount
	{
		get
		{
			int waiting = 0;
			foreach (var entry in Pending.Values)
			{
				if (entry.State is State.Sent or State.Acknowledged)
				{
					waiting++;
				}
			}
			return waiting;
		}
	}

	private static Dictionary<string, long> AppliedBuildKeys => World.Current.AppliedBuildKeys;

	private const float TimeoutSeconds = 5f;

	// RTT-адаптивный таймаут перехода в Unknown: floor TimeoutSeconds, cap 30с
	// (раньше константа объявлялась, а Scan хардкодил 5f).
	private static float UnknownAfterSeconds()
	{
		if (_rttEwma > 0f)
		{
			return Math.Max(TimeoutSeconds, Math.Min(30f, _rttEwma * 3f));
		}
		return TimeoutSeconds;
	}

	private static float _rttEwma;

	private static float _lastHealthLogAt;

	public static event Action UnknownOutcomesPresent;

	public static HashSet<string> PendingBuildKeys(long fleetWorldSeq = long.MaxValue)
	{
		var keys = new HashSet<string>();
		lock (_gate)
		{
			EnumerateBuildKeysLocked(fleetWorldSeq, key =>
			{
				keys.Add(key);
				return true;
			});
		}
		return keys;
	}

	// Дешёвый ответ «есть ли хоть один экранируемый ключ» для проверок вида «ждём ли
	// ещё своих построек» (дивергенция мир-сверки): без аллокации HashSet и с остановкой
	// на первом найденном ключе вместо десериализации JSON всех подходящих записей.
	// Семантика эквивалентна PendingBuildKeys(fleetWorldSeq).Count > 0.
	public static bool HasPendingBuildKeys(long fleetWorldSeq = long.MaxValue)
	{
		lock (_gate)
		{
			bool any = false;
			EnumerateBuildKeysLocked(fleetWorldSeq, _ =>
			{
				any = true;
				return false;
			});
			return any;
		}
	}

	// Единый обход экранируемых ключей построек: sink получает каждый ключ, а вернув
	// false — прерывает обход (дальше первого ключа Has-варианту не нужно).
	// Строго под _gate; правила экранирования — в комментариях веток ниже.
	private static void EnumerateBuildKeysLocked(long fleetWorldSeq, Func<string, bool> sink)
	{
		foreach (var pair in Pending)
		{
			var entry = pair.Value;
			// Unknown-запись старше 30с перестаёт экранировать свои постройки от
			// fleet-реконсиляции: исход так и не выяснен — оптимистичные рельсы, которых
			// нет у хоста, обязаны уйти (живой прогон: ~69 зданий вечно exempt, рассинхрон)
			bool timedOutUnknown = entry.State == State.Unknown && Time.unscaledTime - entry.SentAt > 30f;
			// Applied с неизвестным worldSeq экранировал бы постройку так же бессрочно:
			// OnConfirmed seq не пишет, ack потерялся или пришёл с 0, сводка уже-Applied
			// скипает. Тем же 30с-правилом считаем, что снапшот хоста догнал — иначе
			// вычищенная запись уносила бы Value==0 в словарь и держала exempt вечно
			bool timedOutAppliedWithoutSeq = entry.State == State.Applied && entry.AppliedWorldSeq == 0
				&& Time.unscaledTime - entry.ResolvedAt > 30f;
			// Позитивная формулировка «кого экранируем»: Sent/Acknowledged — всегда,
			// Unknown — пока не отжил 30с, Applied — пока 30с-правило выше не сработало
			// и снапшот хоста её ещё не накрыл (seq неизвестен/больше fleetWorldSeq
			// или применение свежее 10с), Rejected — никогда
			bool shields = entry.State switch
			{
				State.Sent => true,
				State.Acknowledged => true,
				State.Unknown => !timedOutUnknown,
				State.Applied => !timedOutAppliedWithoutSeq
					&& (entry.AppliedWorldSeq == 0
						|| entry.AppliedWorldSeq > fleetWorldSeq
						|| Time.unscaledTime - entry.ResolvedAt < 10f),
				_ => false,
			};
			if (entry.Json == null || !shields)
			{
				continue;
			}
			if (entry.Kind == MsgType.TrackBuildConfirmed)
			{
				try
				{
					var message = MpJson.Deserialize<NetMessage>(entry.Json);
					if (message != null && message.TrackSegments != null)
					{
						var trackSegments = message.TrackSegments;
						foreach (var segment in trackSegments)
						{
							if (segment != null && !sink($"{segment.AssetId}@{segment.X},{segment.Y},{segment.Z},{segment.Rotation}"))
							{
								return;
							}
						}
					}
					if (message == null || message.Bridges == null)
					{
						continue;
					}
					var bridges = message.Bridges;
					foreach (var bridge in bridges)
					{
						if (bridge != null && !sink($"{bridge.AssetId}@{bridge.X},{bridge.Y},{bridge.Z},{bridge.Rotation}"))
						{
							return;
						}
					}
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"PendingCommands.EnumerateBuildKeysLocked failed near MpJson.Deserialize (#2): {ex.Message}");
				}
			}
			else
			{
				if (entry.Kind != MsgType.BuildIntent)
				{
					continue;
				}
				try
				{
					var buildMessage = MpJson.Deserialize<NetMessage>(entry.Json);
					if (buildMessage != null && buildMessage.AssetId != 0
						&& !sink($"{buildMessage.AssetId}@{buildMessage.X},{buildMessage.Y},{buildMessage.Z},{buildMessage.Rotation}"))
					{
						return;
					}
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"PendingCommands.EnumerateBuildKeysLocked failed near MpJson.Deserialize: {ex.Message}");
				}
			}
		}
		if (AppliedBuildKeys.Count > 0)
		{
			foreach (var appliedBuildKey in AppliedBuildKeys)
			{
				// Value==0 сюда больше не попадает (NoteAppliedKeysLocked пропускать
				// стал) — экранируем только пока снапшот хоста не догнал seq постройки
				if (appliedBuildKey.Value > fleetWorldSeq && !sink(appliedBuildKey.Key))
				{
					break;
				}
			}
		}
	}

	public static void OnSent(long opSeq, string wrappedJson)
	{
		// при сбое извлечения — сентинел -1 (тот же, что сам ExtractType возвращает
		// для «Type не найден»), а НЕ Hello: Hello — реальный протокольный тип (=0),
		// и запись с неизвестным kind не должна маскироваться под него в журнале
		// и логах. -1 не совпадает ни с одним MsgType: не оптимистичная, не BuildIntent
		// — исход доузнается штатным Scan-таймаутом → Unknown → OutcomeQuery
		var kind = (MsgType)(-1);
		try
		{
			kind = NetSession.ExtractTypePublic(wrappedJson);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"PendingCommands.OnSent: NetSession.ExtractTypePublic failed: {ex.Message}");
		}
		lock (_gate)
		{
			Pending[opSeq] = new Entry
			{
				OpSeq = opSeq,
				Kind = kind,
				State = State.Sent,
				SentAt = Time.unscaledTime,
				Json = wrappedJson
			};
			PruneLocked();
		}
	}

	/// <summary>VT205-06: подтверждение относится к моей операции — совпадают nonce,
	/// ActorPlayerId и (проверяется в OnConfirmed) вид. Nonce публичен: он ездит в
	/// broadcast подтверждений, поэтому одной его сверки недостаточно.</summary>
	internal static bool IsOwnConfirmation(NetMessage msg, string localNonce, int myPlayerId)
	{
		return msg != null && msg.OpSeq != 0
			&& myPlayerId != 0
			&& msg.ActorPlayerId == myPlayerId
			&& !string.IsNullOrEmpty(localNonce)
			&& string.Equals(msg.JoinNonce, localNonce, StringComparison.Ordinal);
	}

	/// <summary>VT205-06: вид мирового подтверждения обязан соответствовать виду
	/// ожидающей операции. Раньше OnConfirmed(K) принимал любой кадр с тем же OpSeq:
	/// чужой DemolishConfirmed «подтверждал» ожидающий TrackBuildConfirmed.</summary>
	internal static bool IsConfirmationOfKind(MsgType pendingKind, MsgType confirmationType)
	{
		switch (pendingKind)
		{
			case MsgType.BuildIntent:
				return confirmationType == MsgType.BuildConfirmed;
			case MsgType.TrackBuildConfirmed:
				return confirmationType == MsgType.TrackBuildConfirmed;
			case MsgType.DemolishConfirmed:
				return confirmationType == MsgType.DemolishConfirmed;
			case MsgType.VehiclePurchaseIntent:
			case MsgType.VehicleEditIntent:
				return confirmationType == MsgType.VehicleLifecycle || confirmationType == MsgType.RouteSyncMsg;
			case MsgType.RouteEditIntent:
			case MsgType.RouteUnlinkIntent:
				return confirmationType == MsgType.RouteSyncMsg || confirmationType == MsgType.VehicleLifecycle;
			case MsgType.VehicleSetEnabledIntent:
				return confirmationType == MsgType.VehicleSetEnabledIntent || confirmationType == MsgType.VehicleLifecycle;
			case MsgType.RenameIntent:
				return confirmationType == MsgType.Renamed;
			case MsgType.SignalSyncMsg:
				return confirmationType == MsgType.SignalSyncMsg;
			default:
				return false;
		}
	}

	// VT205-06: поздний ack после того, как запись уже стала Applied по world-подтверждению.
	// Ok/NoStream ничего не меняют; NeedsRefresh возвращает в Sent (штатный ретрай по
	// версиям), а терминальный отказ хоста обязан перекрыть ранний Applied и
	// запустить обычный путь отказа (откат оптимизма/тост).
	internal static bool IsLateAckAfterApplied(int resultCode)
	{
		return resultCode != NetSession.OpResultCodes.Ok && resultCode != NetSession.OpResultCodes.NoStream;
	}

	/// <summary>VT205-06: OperationSummary адресуется владельцу nonce (хост штампует
	/// JoinNonce каноническим nonce получателя).</summary>
	internal static bool IsOwnOperationSummary(NetMessage msg, string localNonce)
	{
		return msg != null && !string.IsNullOrEmpty(localNonce)
			&& string.Equals(msg.JoinNonce, localNonce, StringComparison.Ordinal);
	}

	public static void OnAck(long opSeq, int resultCode, long worldSeq = 0, int rejectReason = 0)
	{
		// под _gate — только мутации журнала и логи: чужой код (UI-тосты, событие
		// с сетевой отправкой, ресинк/откаты мира) копится в эти флаги и исполняется
		// после лока — тот же паттерн, что в MarkUnknownAndQuery/OnVersionsArrived
		bool clearBuildPreview = false;
		bool raiseUnknownOutcomes = false;
		string toastText = null;
		string demolitionJson = null;
		string removalJson = null;
		string removalReasonId = null;
		List<string> optimisticRejectJsons = null;
		lock (_gate)
		{
			if (!Pending.TryGetValue(opSeq, out var pending))
			{
				return;
			}
			if (!pending.RttSampled)
			{
				pending.RttSampled = true;
				float roundTripSeconds = Time.unscaledTime - pending.SentAt;
				if (roundTripSeconds is > 0f and < 60f)
				{
					_rttEwma = _rttEwma <= 0f ? roundTripSeconds : (_rttEwma * 0.8f + roundTripSeconds * 0.2f);
				}
			}
			if (pending.State == State.Applied)
			{
				// worldSeq всё равно фиксируем: запись могла стать Applied через
				// OnConfirmed ДО эйса (мировой кадр применяется раньше по FIFO) —
				// без seq ключи построек навсегда выпадали из fleet-сверки (Value==0)
				if (worldSeq > 0 && pending.AppliedWorldSeq == 0)
				{
					pending.AppliedWorldSeq = worldSeq;
				}
				if (!IsLateAckAfterApplied(resultCode))
				{
					return;
				}
				MpLog.Info(
					$"PENDING seq={opSeq} ({pending.Kind}) late ack code={resultCode} after Applied — re-resolving");
				pending.State = State.Sent;
				pending.ResultCode = -1;
				pending.AppliedWorldSeq = 0;
			}
			clearBuildPreview = pending.Kind == MsgType.BuildIntent;
			if (resultCode == NetSession.OpResultCodes.NeedsRefresh && RefreshExhausted(pending.Retries))
			{
				resultCode = NetSession.OpResultCodes.StaleVersion;
			}
			switch (resultCode)
			{
				case NetSession.OpResultCodes.Ok:
					pending.State = !IsOptimisticKind(pending.Kind) ? State.Acknowledged : State.Applied;
					pending.ResolvedAt = Time.unscaledTime;
					pending.AppliedWorldSeq = worldSeq;
					MpLog.Dbg($"PENDING seq={opSeq} ({pending.Kind}) -> {pending.State}");
					break;
				case NetSession.OpResultCodes.NeedsRefresh:
					// needs-refresh: остаётся Sent — OnVersionsArrived повторит со свежими
					// версиями. Retries++ ЗДЕСЬ убивал retry (фильтр <1 никогда
					// не проходил). Инкремент только в OnVersionsArrived после реальной попытки.
					pending.ResultCode = resultCode;
					MpLog.Info($"PENDING seq={opSeq} ({pending.Kind}) needs-refresh — waiting for versions");
					toastText = MpStrings.Get("mp_action_needs_refresh");
					break;
				case NetSession.OpResultCodes.NoStream:
					// контракт CommandPipeline.AckCodeOf: NoStream = «записи нет,
					// клиент перезапросит статус», а НЕ вердикт. Падение в default
					// закрывало запись как Rejected навсегда — переводим в Unknown,
					// исход доузнаётся штатным OutcomeQuery (событие зовём вне _gate —
					// как в MarkUnknownAndQuery; подписчик только отправляет запрос)
					pending.State = State.Unknown;
					pending.ResultCode = resultCode;
					pending.ResolvedAt = Time.unscaledTime;
					MpLog.Info($"PENDING seq={opSeq} ({pending.Kind}) no-stream — querying host outcome");
					raiseUnknownOutcomes = true;
					break;
				default:
					pending.State = State.Rejected;
					pending.ResultCode = resultCode;
					pending.ResolvedAt = Time.unscaledTime;
					string reasonText = DescribeCode(resultCode);
					if (resultCode == NetSession.OpResultCodes.Rejected && rejectReason != 0)
					{
						string reasonId = RejectReasonCodes.IdOf(rejectReason);
						if (!string.IsNullOrEmpty(reasonId))
						{
							reasonText = MpStrings.Reason(reasonId);
						}
					}
					MpLog.Info(
						$"PENDING seq={opSeq} ({pending.Kind}) REJECTED code={resultCode} "
							+ $"reason={rejectReason} ({reasonText}) json={pending.Json ?? "<null>"}");
					toastText = MpStrings.Get("mp_action_rejected_with", reasonText);
					// coop-снос оптимистичен — объект удалён локально, отказ хоста
					// обязан вернуть его адресным ресинком
					if (pending.Kind == MsgType.DemolishConfirmed && !string.IsNullOrEmpty(pending.Json))
					{
						demolitionJson = pending.Json;
					}
					if (IsRemovalRequest(pending.Kind))
					{
						removalJson = pending.Json;
						removalReasonId = RejectReasonCodes.IdOf(rejectReason) ?? string.Empty;
					}
					// прямой reject TrackBuildConfirmed: оптимистично построенное на клиенте
					// никто не откатывал — высоты/мосты оставались локально навсегда
					// (fleet убирал здания, рельеф — никогда)
					if (pending.Kind == MsgType.TrackBuildConfirmed && !string.IsNullOrEmpty(pending.Json))
					{
						(optimisticRejectJsons ??= new List<string>()).Add(pending.Json);
					}
					// VT205-18: локальная правка расписания оптимистична — отклонённый
					// интент обязан вернуть канонический RouteSyncMsg (через
					// VehicleResyncRequest), иначе клиент навсегда остаётся на своей версии.
					if ((pending.Kind == MsgType.RouteEditIntent || pending.Kind == MsgType.RouteUnlinkIntent)
						&& !string.IsNullOrEmpty(pending.Json))
					{
						(optimisticRejectJsons ??= new List<string>()).Add(pending.Json);
					}
					break;
			}
		}
		// побочные эффекты — строго вне _gate
		if (clearBuildPreview)
		{
			ClearBuildPreviewSafely("OnAck");
		}
		if (!string.IsNullOrEmpty(removalJson))
		{
			int attempt = RejectRemovalRequest(removalJson, removalReasonId);
			if (attempt > 0)
			{
				// запрос повторится сам — «действие отклонено» было бы неправдой
				toastText = attempt == 1 ? MpStrings.Get("mp_removal_queued") : null;
			}
		}
		if (toastText != null)
		{
			Notify(toastText);
		}
		if (raiseUnknownOutcomes)
		{
			UnknownOutcomesPresent?.Invoke();
		}
		if (demolitionJson != null)
		{
			RollbackRejectedDemolition(demolitionJson, string.Empty);
		}
		if (optimisticRejectJsons != null)
		{
			RollbackRejectedTracks(optimisticRejectJsons, string.Empty);
		}
	}

	public static void OnConfirmed(long opSeq, MsgType confirmationType)
	{
		// как в OnAck: ClearMine делает сетевую отправку (BuildGhostSync), поэтому
		// под _gate — только флаг, а сам вызов — строго после лока
		bool clearBuildPreview = false;
		lock (_gate)
		{
			if (Pending.TryGetValue(opSeq, out var pending))
			{
				if (!IsConfirmationOfKind(pending.Kind, confirmationType))
				{
					MpLog.Info(
						$"PENDING seq={opSeq} ({pending.Kind}) confirmation kind {confirmationType} does not match — ignored");
					return;
				}
				if (pending.Kind == MsgType.BuildIntent)
				{
					clearBuildPreview = true;
				}
				if (pending.State != State.Applied)
				{
					if (!pending.RttSampled)
					{
						pending.RttSampled = true;
						float roundTripSeconds = Time.unscaledTime - pending.SentAt;
						if (roundTripSeconds is > 0f and < 60f)
						{
							_rttEwma = _rttEwma <= 0f ? roundTripSeconds : (_rttEwma * 0.8f + roundTripSeconds * 0.2f);
						}
					}
					pending.State = State.Applied;
					pending.ResolvedAt = Time.unscaledTime;
					MpLog.Dbg($"PENDING seq={opSeq} ({pending.Kind}) -> Applied (confirmed)");
				}
			}
		}
		// побочные эффекты — вне _gate
		if (clearBuildPreview)
		{
			ClearBuildPreviewSafely("OnConfirmed");
		}
	}

	public static void OnOperationSummary(long[] seqs, byte[] outcomes, long[] worldSeqs)
	{
		if (seqs == null || outcomes == null || seqs.Length == 0)
		{
			return;
		}
		// как в OnAck: под _gate — только мутации журнала, а откаты оптимистичных
		// операций для отвергнутых команд (ресинк снесённого, откат рельсов, закрытие
		// превью) копятся в эти поля и исполняются после лока
		bool clearBuildPreview = false;
		List<string> demolitionJsons = null;
		List<string> trackRejectJsons = null;
		lock (_gate)
		{
			for (int i = 0; i < seqs.Length && i < outcomes.Length; i++)
			{
				if (Pending.TryGetValue(seqs[i], out var pending) && pending.State != State.Applied)
				{
					// терминальный вердикт по своей стройке закрывает превью «ждёт
					// подтверждения» — тот же clearBuildPreview до switch, что в OnAck
					if (pending.Kind == MsgType.BuildIntent)
					{
						clearBuildPreview = true;
					}
					switch (outcomes[i])
					{
						case 1:
							pending.State = State.Applied;
							pending.ResolvedAt = Time.unscaledTime;
							// сводка несёт worldSeq каждой op — без него
							// AppliedWorldSeq оставался 0, и исключение «свежеприменённой
							// стройки» из fleet-сверки не срабатывало
							if (worldSeqs != null && i < worldSeqs.Length && worldSeqs[i] > 0)
							{
								pending.AppliedWorldSeq = worldSeqs[i];
							}
							MpLog.Info($"PENDING seq={seqs[i]} resolved by summary -> Applied");
							break;
						case 2:
						case 3:
						case 4:
							// те же откаты, что делает OnAck для reject (сводка может быть
							// единственным носителем вердикта) — разбор в хелпере ниже
							ResolveRejectedBySummary(pending, seqs[i], outcomes[i], ref demolitionJsons, ref trackRejectJsons);
							break;
					}
				}
			}
		}
		// побочные эффекты — строго вне _gate, как в OnAck: ClearMine делает
		// сетевую отправку, RequestBuildingResync ставит ключ в очередь, а
		// RemovalFlow трогает мир
		if (clearBuildPreview)
		{
			ClearBuildPreviewSafely("OnOperationSummary");
		}
		RollbackRejectedDemolitions(demolitionJsons, " (summary)");
		RollbackRejectedTracks(trackRejectJsons, " (summary)");
		if (worldSeqs == null)
		{
			return;
		}
		long latestWorldSeq = MultiplayerState.ClientWorldSeq;
		for (int i = 0; i < worldSeqs.Length; i++)
		{
			if (worldSeqs[i] > latestWorldSeq)
			{
				latestWorldSeq = worldSeqs[i];
			}
		}
		MultiplayerState.ClientWorldSeq = latestWorldSeq;
	}

	// Терминальный reject из сводки: только при ПЕРВОМ переходе в Rejected (сводка
	// приходит каждые 5с и несёт все недавние вердикты — повторно не откатываем),
	// json откаты копятся в списки и исполняются вызывающим СТРОГО вне _gate
	private static void ResolveRejectedBySummary(Entry pending, long seq, byte outcome, ref List<string> demolitionJsons, ref List<string> trackRejectJsons)
	{
		if (pending.State != State.Rejected)
		{
			MpLog.Info($"PENDING seq={seq} resolved by summary -> Rejected (outcome {outcome})");
			if (pending.Kind == MsgType.DemolishConfirmed && !string.IsNullOrEmpty(pending.Json))
			{
				(demolitionJsons ??= new List<string>()).Add(pending.Json);
			}
			if (pending.Kind == MsgType.TrackBuildConfirmed && !string.IsNullOrEmpty(pending.Json))
			{
				(trackRejectJsons ??= new List<string>()).Add(pending.Json);
			}
			if ((pending.Kind == MsgType.RouteEditIntent || pending.Kind == MsgType.RouteUnlinkIntent || IsRemovalRequest(pending.Kind))
				&& !string.IsNullOrEmpty(pending.Json))
			{
				(trackRejectJsons ??= new List<string>()).Add(pending.Json);
			}
		}
		pending.State = State.Rejected;
		// байты сводки — терминальные исходы OperationStreams.OpRec.Outcome:
		// 2 — отвергнуто, 3 — дубль устаревшей ревизии, 4 — истёкший отложенный;
		// переводим их в коды OperationResult, которые читают UI и логи
		pending.ResultCode = outcome switch
		{
			3 => NetSession.OpResultCodes.StaleVersion,
			4 => NetSession.OpResultCodes.DeferredExpired,
			_ => NetSession.OpResultCodes.Rejected,
		};
		pending.ResolvedAt = Time.unscaledTime;
	}

	/// <summary>Закрытие превью «ждёт подтверждения»: ClearMine делает сетевую отправку
	/// (BuildGhostSync), поэтому зовётся строго вне _gate; отказ — не роняет обработку вердикта.</summary>
	private static void ClearBuildPreviewSafely(string where)
	{
		try
		{
			ModEntry.BuildPreview?.ClearMine();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"PendingCommands.{where}: BuildPreview.ClearMine failed: {ex.Message}");
		}
	}

	// coop-снос оптимистичен — объект удалён локально, отказ хоста обязан
	// вернуть его адресным ресинком; отказ одного json не роняет остальные
	private static void RollbackRejectedDemolitions(List<string> jsons, string where)
	{
		if (jsons == null)
		{
			return;
		}
		foreach (string json in jsons)
		{
			RollbackRejectedDemolition(json, where);
		}
	}

	private static void RollbackRejectedDemolition(string json, string where)
	{
		try
		{
			var demolitionMsg = MpJson.Deserialize<NetMessage>(json);
			if (demolitionMsg != null && demolitionMsg.Obstacles != null)
			{
				for (int oi = 0; oi < demolitionMsg.Obstacles.Length; oi++)
				{
					BuildingResyncRequests.Request(demolitionMsg.Obstacles[oi], "coop demolition rejected");
				}
			}
		}
		catch (Exception exDemol)
		{
			MpLog.WorldFault("PendingCommands.RollbackRejectedDemolition", exDemol);
		}
	}

	// оптимистично построенные рельсы/высоты откатывает тот же путь, что и прямой
	// reject: fleet убирал здания, рельеф — никогда; отказ одного json не роняет остальные
	private static void RollbackRejectedTracks(List<string> jsons, string where)
	{
		if (jsons == null)
		{
			return;
		}
		foreach (string json in jsons)
		{
			RollbackRejectedTrack(json, where);
		}
	}

	private static bool IsRemovalRequest(MsgType kind)
	{
		return kind is MsgType.RemovalAnalysisRequest or MsgType.RemovalConfirm;
	}

	private static int RejectRemovalRequest(string json, string reasonId)
	{
		try
		{
			return RemovalFlow.OnRequestRejected(MpJson.Deserialize<NetMessage>(json), reasonId);
		}
		catch (Exception ex)
		{
			MpLog.Error($"PendingCommands: rejected removal request: {ex.Message}");
			return 0;
		}
	}

	private static void RollbackRejectedTrack(string json, string where)
	{
		try
		{
			var message = MpJson.Deserialize<NetMessage>(json);
			if (message != null && (message.Type == MsgType.RouteEditIntent || message.Type == MsgType.RouteUnlinkIntent))
			{
				RollbackRejectedRoute(message, where);
				return;
			}
			if (message != null && IsRemovalRequest(message.Type))
			{
				RemovalFlow.OnRequestRejected(message, null);
				return;
			}
			RemovalFlow.OnDirectTrackRejected(json);
		}
		catch (Exception exTrack)
		{
			MpLog.WorldFault("PendingCommands.RollbackRejectedTrack", exTrack);
		}
	}

	// VT205-18: отклонённая правка маршрута не откатывается локально (оптимистичного
	// undo у расписания нет) — снимаем dirty-переотправку и просим хост прислать
	// канонический снапшот через уже существующий VehicleResyncRequest (ответ вне
	// окна операции, буфер отклонённого ack его не выбрасывает).
	private static void RollbackRejectedRoute(NetMessage message, string where)
	{
		int[] vehicleIds = RouteEditSync.ResyncVehicleIds(message);
		if (vehicleIds.Length == 0 && message.Route != null && message.Route.Id != 0)
		{
			vehicleIds = RouteEditSync.LocalRouteVehicleIds(message.Route.Id);
		}
		if (vehicleIds.Length == 0)
		{
			return;
		}
		RouteEditSync.ForgetDirty(vehicleIds);
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			return;
		}
		net.SendToHost(MpJson.Serialize(new NetMessage
		{
			Type = MsgType.VehicleResyncRequest,
			VehicleIds = vehicleIds
		}));
		MpLog.Info(
			$"Route reject resync{where}: requested canonical state for vehicle(s) [{string.Join(",", vehicleIds)}] "
				+ $"(seq={message.OpSeq})");
	}

	public static void Reset() => World.Reset();

	/// <summary>Гость входит заново: прежний поток команд хост закроет, ответов на них не будет.
	/// Сколько действий осталось без ответа, игрок узнает, когда мир загрузится.</summary>
	internal static void Abandon()
	{
		int unanswered = 0;
		lock (_gate)
		{
			foreach (var entry in Pending.Values)
			{
				if (entry.State is State.Sent or State.Unknown)
				{
					unanswered++;
					MpLog.Info($"PENDING seq={entry.OpSeq} ({entry.Kind}) abandoned: joining anew, the host's answer will not come");
				}
			}
			Pending.Clear();
		}
		MultiplayerState.UnansweredBeforeRejoin += unanswered;
	}

	internal static void TellAboutAbandoned()
	{
		int unanswered = MultiplayerState.UnansweredBeforeRejoin;
		MultiplayerState.UnansweredBeforeRejoin = 0;
		if (unanswered > 0)
		{
			Notify(MpStrings.Get("mp_reconnect_unanswered", unanswered));
		}
	}

	// Ожидает свежих версий для повтора: Sent либо уже переведённая таймаутом в Unknown.
	// Ответ needs-refresh приходит и позже пяти секунд (отложенная команда ждёт свои
	// рельсы, VersionSync идёт по низкой очереди): запись в Unknown повтор не брал —
	// команда оставалась Unknown до конца сессии с запросом исхода каждые 5 с
	private static bool WaitingForVersions(State state)
	{
		return state == State.Sent || state == State.Unknown;
	}

	private const int MaxRefreshRetries = 3;

	// Повторы со свежими версиями кончились. Хост такую команду не применил и не запомнил, спрашивать
	// об исходе некого: это отказ с обычным откатом, а не «исход неизвестен» с запросом каждые 5 с
	internal static bool RefreshExhausted(int retries)
	{
		return retries >= MaxRefreshRetries;
	}

	public static void OnVersionsArrived()
	{
		List<Entry> entries = null;
		lock (_gate)
		{
			foreach (var pair in Pending)
			{
				var pending = pair.Value;
				// ретраёв needs-refresh было ровно 1: третья подряд
				// стройка в одной зоне оставалась Unknown навсегда (OutcomeQuery каждые
				// 5с до конца сессии). 3 ретрая покрывают цепочку быстрых правок.
				if (pending.ResultCode == NetSession.OpResultCodes.NeedsRefresh && WaitingForVersions(pending.State) && !RefreshExhausted(pending.Retries) && !string.IsNullOrEmpty(pending.Json))
				{
					entries ??= new List<Entry>();
					entries.Add(pending);
				}
			}
		}
		if (entries == null)
		{
			return;
		}
		foreach (var pendingEntry in entries)
		{
			try
			{
				var net = ModEntry.Net;
				if (net == null || !net.IsActive || net.IsHost)
				{
					break;
				}
				var message = MpJson.Deserialize<NetMessage>(pendingEntry.Json);
				if (message != null)
				{
					message.ExpectedKeys = null;
					message.ExpectedVersions = null;
					message = ObjectVersions.EnrichWithVersions(message);
					string retryJson = MpJson.Serialize(message);
					bool wasSent = false;
					// мутации живой записи — только под _gate: вне лока их читают
					// Scan/OnAck/TryGetState, а wasSent-гвард был мёртвым —
					// писал State=Sent и тут же читал его же
					lock (_gate)
					{
						wasSent = Pending.TryGetValue(pendingEntry.OpSeq, out var live)
							&& ReferenceEquals(live, pendingEntry)
							&& WaitingForVersions(live.State)
							&& !RefreshExhausted(live.Retries)
							&& live.ResultCode == NetSession.OpResultCodes.NeedsRefresh;
						if (wasSent)
						{
							pendingEntry.Json = retryJson;
							pendingEntry.Retries++;
							pendingEntry.State = State.Sent;
							pendingEntry.SentAt = Time.unscaledTime;
							pendingEntry.ResultCode = -1;
						}
					}
					if (!wasSent)
					{
						MpLog.Dbg($"PENDING seq={pendingEntry.OpSeq} retry aborted (state changed during collection)");
					}
					else
					{
						MpLog.Info($"PENDING seq={pendingEntry.OpSeq} ({pendingEntry.Kind}) needs-refresh retry with fresh versions");
						net.SendToHostRaw(retryJson);
					}
				}
			}
			catch (Exception ex)
			{
				MpLog.Error($"NeedsRefresh retry failed: {ex.Message}");
			}
		}
	}

	public static void MarkUnknownAndQuery(long opSeq, string messageKey = null)
	{
		lock (_gate)
		{
			if (!Pending.TryGetValue(opSeq, out var pending) || pending.State == State.Applied || pending.State == State.Rejected)
			{
				return;
			}
			pending.State = State.Unknown;
			pending.ResolvedAt = Time.unscaledTime;
			MpLog.Info($"PENDING seq={opSeq} -> UNKNOWN (local wait exhausted; querying host outcome)");
		}
		Notify(MpStrings.Get(messageKey ?? "mp_action_unknown_timeout"));
		UnknownOutcomesPresent?.Invoke();
	}

	public static void Scan()
	{
		List<Entry> entries = null;
		bool anyNoisy = false;
		bool onlyRegions = true;
		int unknownCount = 0;
		lock (_gate)
		{
			float unknownAfterSeconds = UnknownAfterSeconds();
			foreach (var pair in Pending)
			{
				var pending = pair.Value;
				if ((pending.State == State.Sent || pending.State == State.Acknowledged)
					&& Time.unscaledTime - pending.SentAt > unknownAfterSeconds)
				{
					entries ??= new List<Entry>();
					entries.Add(pending);
				}
			}
			if (entries != null)
			{
				foreach (var pendingEntry in entries)
				{
					// хост уже принял и применил (Acknowledged): ждём только подтверждение-эхо, игроку
					// сообщать нечего
					if (pendingEntry.State != State.Acknowledged)
					{
						anyNoisy = true;
						onlyRegions &= pendingEntry.Kind == MsgType.RegionUnlockIntent;
					}
					pendingEntry.State = State.Unknown;
					pendingEntry.ResolvedAt = Time.unscaledTime;
					MpLog.Info(
						$"PENDING seq={pendingEntry.OpSeq} ({pendingEntry.Kind}) -> UNKNOWN (timeout {unknownAfterSeconds:0.0}s, "
							+ $"rtt={(int)(_rttEwma * 1000f)}ms, исход неизвестен)");
				}
			}
			foreach (var pendingPair in Pending)
			{
				if (pendingPair.Value.State == State.Unknown)
				{
					unknownCount++;
				}
			}
			PruneLocked();
			try
			{
				var net = ModEntry.Net;
				if (net != null && net.IsActive && !net.IsHost && Time.unscaledTime - _lastHealthLogAt > 30f)
				{
					_lastHealthLogAt = Time.unscaledTime;
					MpLog.Info(
						$"NET HEALTH: rtt={(int)(_rttEwma * 1000f)}ms timeout={unknownAfterSeconds:0.0}s pending={Pending.Count} "
							+ $"unknown={unknownCount} outbox={NetSession.DescribeOutboxHealth() ?? "?"}");
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"PendingCommands.Scan failed: {ex.Message}");
			}
		}
		// тост и событие — вне _gate, как в MarkUnknownAndQuery: подписчик
		// лезет в сеть (OutcomeQuery), UI показывает тост
		if (anyNoisy)
		{
			// ответ о регионе идёт следом за его городами
			Notify(MpStrings.Get(onlyRegions ? "mp_action_region_loading" : "mp_action_unknown_timeout"));
		}
		if (unknownCount > 0)
		{
			UnknownOutcomesPresent?.Invoke();
		}
	}

	private static bool IsOptimisticKind(MsgType kind)
	{
		switch (kind)
		{
			case MsgType.BuildIntent:
			case MsgType.VehicleEditIntent:
			case MsgType.RouteEditIntent:
			case MsgType.RouteUnlinkIntent:
			case MsgType.LabResearchIntent:
			case MsgType.RegionUnlockIntent:
			case MsgType.DepositSlotIntent:
			case MsgType.ContractIntent:
			case MsgType.TerrainEditIntent:
			case MsgType.RailElectrificationIntent:
			case MsgType.ConveyorFlipIntent:
			case MsgType.TNTIntent:
			// денежные интенты стали командными: применяются
			// хостом синхронно до ack, отдельного подтверждения нет — оптимистичные
			case MsgType.VehicleTowIntent:
			case MsgType.LoanIntent:
			case MsgType.CityFundIntent:
			case MsgType.StorageLinkIntent:
			case MsgType.HqUpgradeIntent:
			case MsgType.ReplacementSettingsIntent:
				return true;
			default:
				return ClosesByAckOnly(kind);
		}
	}

	// настройки устройств, складов, провода и служебные команды сноса области: хост применяет
	// до ack, своего подтверждения с номером операции гость не получает
	private static bool ClosesByAckOnly(MsgType kind)
	{
		switch (kind)
		{
			case MsgType.DeviceRecipeIntent:
			case MsgType.DeviceEnabledIntent:
			case MsgType.DeviceSwapIntent:
			case MsgType.FilterIntent:
			case MsgType.MineEnabledIntent:
			case MsgType.StorageItemIntent:
			case MsgType.VehicleUnitStorageIntent:
			case MsgType.WireSyncMsg:
			case MsgType.RemovalAnalysisRequest:
			case MsgType.RemovalConfirm:
			case MsgType.RemovalCancel:
			case MsgType.RemovalStatusRequest:
				return true;
			default:
				return false;
		}
	}

	private static void NoteAppliedKeysLocked(Entry e)
	{
		if (e.State != State.Applied || e.Json == null || e.Kind != MsgType.BuildIntent && e.Kind != MsgType.TrackBuildConfirmed)
		{
			return;
		}
		// seq неизвестен — ключ в словаре получил бы Value==0 и экранировал постройку
		// бессрочно. PruneLocked зовёт нас строго позже 30с после ResolvedAt, т.е.
		// льгота из PendingBuildKeys уже отжита — вычищенная запись щадить не должна
		if (e.AppliedWorldSeq == 0)
		{
			return;
		}
		try
		{
			var message = MpJson.Deserialize<NetMessage>(e.Json);
			if (message == null)
			{
				return;
			}
			if (e.Kind == MsgType.BuildIntent && message.AssetId != 0)
			{
				AppliedBuildKeys[$"{message.AssetId}@{message.X},{message.Y},{message.Z},{message.Rotation}"] = e.AppliedWorldSeq;
			}
			if (e.Kind == MsgType.TrackBuildConfirmed)
			{
				if (message.TrackSegments != null)
				{
					var trackSegments = message.TrackSegments;
					foreach (var segment in trackSegments)
					{
						if (segment != null)
						{
							AppliedBuildKeys[$"{segment.AssetId}@{segment.X},{segment.Y},{segment.Z},{segment.Rotation}"] =
								e.AppliedWorldSeq;
						}
					}
				}
				if (message.Bridges != null)
				{
					var bridges = message.Bridges;
					foreach (var bridge in bridges)
					{
						if (bridge != null)
						{
							AppliedBuildKeys[$"{bridge.AssetId}@{bridge.X},{bridge.Y},{bridge.Z},{bridge.Rotation}"] =
								e.AppliedWorldSeq;
						}
					}
				}
			}
			if (AppliedBuildKeys.Count > 1024)
			{
				var appliedKeysByAge = new List<string>(AppliedBuildKeys.Keys);
				appliedKeysByAge.Sort((a, b) => AppliedBuildKeys[a].CompareTo(AppliedBuildKeys[b]));
				for (int trimIndex = 0; trimIndex < appliedKeysByAge.Count - 1024; trimIndex++)
				{
					AppliedBuildKeys.Remove(appliedKeysByAge[trimIndex]);
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"PendingCommands.NoteAppliedKeysLocked failed: {ex.Message}");
		}
	}

	private static void PruneLocked()
	{
		if (Pending.Count <= 256)
		{
			return;
		}
		List<long> expiredOpSeqs = null;
		foreach (var pair in Pending)
		{
			if ((pair.Value.State == State.Applied || pair.Value.State == State.Rejected)
				&& Time.unscaledTime - pair.Value.ResolvedAt > 30f)
			{
				expiredOpSeqs ??= new List<long>();
				expiredOpSeqs.Add(pair.Key);
			}
		}
		if (expiredOpSeqs == null)
		{
			return;
		}
		foreach (long expiredOpSeq in expiredOpSeqs)
		{
			if (Pending.TryGetValue(expiredOpSeq, out var pending))
			{
				NoteAppliedKeysLocked(pending);
			}
			Pending.Remove(expiredOpSeq);
		}
	}

	public static bool TryGetState(long opSeq, out State state, out int resultCode)
	{
		lock (_gate)
		{
			if (Pending.TryGetValue(opSeq, out var pending))
			{
				state = pending.State;
				resultCode = pending.ResultCode;
				return true;
			}
		}
		state = State.Unknown;
		resultCode = -1;
		return false;
	}

	public static string DescribeCode(int code)
	{
		return MpStrings.DescribeResultCode(code);
	}

	private static void Notify(string text)
	{
		try
		{
			ModEntry.NotifyStatic(text);
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"PendingCommands.Notify: ModEntry.NotifyStatic failed: {ex.Message}");
		}
	}
}
