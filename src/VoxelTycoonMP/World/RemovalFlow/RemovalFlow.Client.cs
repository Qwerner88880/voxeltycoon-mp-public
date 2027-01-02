using System.Diagnostics;
using System;
using System.Collections.Generic;
using System.Threading;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;
// Снос с подтверждением, клиент: запрос анализа, показ плана, подтверждение или отмена, таймауты.
public static partial class RemovalFlow
{
	internal static readonly List<Building> PendingRemovals = new();

	// отложенные перестройки путей (сериализованные TrackBuildConfirmed): контур
	// подтверждения был занят на момент постройки — раньше такие уходили хосту
	// напрямую, мимо анализа, и задетые маршруты не показывались игроку диалогом.
	// Отправляет ClientTick, когда контур свободен
	private static readonly List<string> PendingTrackRebuilds = new();

	private const int RemovalChunkSize = 250;

	private static long _demolishPlanOpCounter;

	// отдельное пространство id внутри общей << 40 схемы DemolitionSync (см. ClientTick)
	private const long BatchIdNamespace = 1L << 32;

	private static long PlanOperationId(int playerId, long counter)
	{
		return ((long)playerId << 40) | BatchIdNamespace | (uint)counter;
	}

	/// <summary>Снос бульдозером по плану хоста, а не попутный снос инструмента стройки.</summary>
	internal static bool IsPlanOperation(long operationId)
	{
		return (operationId & BatchIdNamespace) != 0;
	}

	private static int _nextRequestId;

	// TTL плана на хосте — из единого источника RemovalPlanStore, чтобы таймаут
	// решения клиента не разъезжался со временем жизни плана на хосте
	private static readonly long HostPlanTtl = RemovalPlanStore.TtlStopwatchTicks;

	private static readonly long ResponseGrace = TimeSpan.FromSeconds(30.0).Ticks / 10000000 * Stopwatch.Frequency;

	private static readonly long StatusPollInterval = TimeSpan.FromSeconds(10.0).Ticks / 10000000 * Stopwatch.Frequency;

	// Хост принимает анализ сноса раз в 10 с, подтверждение — раз в 5 с. Точный остаток окна
	// гостю неизвестен, поэтому спрашиваем каждые 3 с; попыток хватает с запасом на оба окна
	private static readonly long RetryInterval = 3L * Stopwatch.Frequency;

	internal const int MaxRequestRetries = 6;

	private static long NowStamp => Stopwatch.GetTimestamp();

	private static void ManageTimeouts()
	{
		var net = ModEntry.Net;
		bool disconnected = net == null || !net.IsActive || !net.IsConnected;
		lock (PendingOps)
		{
			if (disconnected)
			{
				// сессии нет — исход зависших op не узнать: контур сбрасывается целиком,
				// помечать op по одному нет смысла (OnSessionLost всё равно чистит всё)
				HandleSessionLost();
				return;
			}
			if (PendingOps.Count == 0)
			{
				return;
			}
			long nowStamp = NowStamp;
			List<int> timedOutRequestIds = null;
			List<int> exhaustedRequestIds = null;
			foreach (var pendingRequest in PendingOps)
			{
				var op = pendingRequest.Value;
				switch (op.State)
				{
					case PendingOpState.AwaitingAnalysis:
					case PendingOpState.AwaitingOutcome:
						if (nowStamp - op.Stamp > HostPlanTtl + ResponseGrace)
						{
							op.State = PendingOpState.UnknownOutcome;
							op.Stamp = nowStamp;
							MpLog.Info($"REMOVAL-TIMEOUT: request {pendingRequest.Key} no host response, outcome unknown — polling");
						}
						break;
					case PendingOpState.AwaitingDecision:
						if (nowStamp - op.Stamp > HostPlanTtl)
						{
							(timedOutRequestIds ??= new List<int>()).Add(pendingRequest.Key);
						}
						break;
					case PendingOpState.WaitingRetry:
						if (nowStamp - op.Stamp > RetryInterval && CanSendToHost(net))
						{
							ResendRequest(net, pendingRequest.Key, op);
						}
						break;
					case PendingOpState.UnknownOutcome:
						if (nowStamp - op.Stamp > StatusPollInterval)
						{
							op.Stamp = nowStamp;
							op.Polls++;
							if (op.Polls > 6)
							{
								// план хоста истёк/эвикнутен — исхода не будет никогда:
								// раньше поллинг шёл вечно и HasPendingOp навсегда глушил
								// весь контур сноса
								(exhaustedRequestIds ??= new List<int>()).Add(pendingRequest.Key);
							}
							else
							{
								SendStatusRequest(net, pendingRequest.Key);
							}
						}
						break;
				}
			}
			if (timedOutRequestIds != null)
			{
				for (int i = 0; i < timedOutRequestIds.Count; i++)
				{
					var timedOut = PendingOps[timedOutRequestIds[i]];
					MpLog.Info($"REMOVAL-PLAN-EXPIRED: request {timedOutRequestIds[i]} — closing dialog, canceling, restoring");
					RemovalConfirmDialog.Hide();
					CancelPlan(timedOut.PlanId, timedOutRequestIds[i]);
				}
			}
			if (exhaustedRequestIds != null)
			{
				for (int i = 0; i < exhaustedRequestIds.Count; i++)
				{
					var exhausted = PendingOps[exhaustedRequestIds[i]];
					MpLog.Info(
						$"REMOVAL-UNKNOWN-GIVE-UP: request {exhaustedRequestIds[i]} after "
							+ $"{exhausted.Polls} polls — rollback + world resync");
					if (exhausted.Kind == RemovalPlanStore.KindTrackRebuild && !string.IsNullOrEmpty(exhausted.PayloadJson))
					{
						try
						{
							RollbackLocalTrackRebuild(exhausted.PayloadJson);
						}
						catch (Exception exRb)
						{
							MpLog.Error($"REMOVAL-UNKNOWN-GIVE-UP rollback: {exRb.Message}");
						}
					}
					PendingOps.Remove(exhaustedRequestIds[i]);
					ModEntry.NotifyStatic(MpStrings.Get("mp_apply_fail_resync"));
					RequestWorldReconciliation();
				}
			}
		}
	}

	private static void RequestWorldReconciliation()
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive)
			{
				net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.BuildingResyncRequest,
					JoinNonce = MultiplayerState.ClientJoinNonce
				}));
				net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.VehicleResyncRequest,
					JoinNonce = MultiplayerState.ClientJoinNonce
				}));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"RequestWorldReconciliation failed: {ex.Message}");
		}
	}

	public static void OnSessionLost()
	{
		if (_dialogOpen)
		{
			RemovalConfirmDialog.Reset();
			_dialogOpen = false;
		}
		lock (PendingRemovals)
		{
			PendingRemovals.Clear();
		}
		// отложенные перестройки ссылаются на мир потерянной сессии — не отправлять
		// их в новую (оптимистичная локальная постройка сверьётся ресинком сессии,
		// как и висящие PendingOps)
		lock (PendingTrackRebuilds)
		{
			PendingTrackRebuilds.Clear();
		}
		lock (PendingOps)
		{
			// зависшая операция блокирует все будущие запросы (HasPendingOp/SendAnalysis
			// отказывают при Count>0) — после потери хоста обязана быть снята
			PendingOps.Clear();
		}
	}

	private static void HandleSessionLost()
	{
		OnSessionLost();
	}

	private static void SendStatusRequest(NetSession net, int requestId)
	{
		try
		{
			net.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.RemovalStatusRequest,
				RequestId = requestId,
				JoinNonce = MultiplayerState.ClientJoinNonce
			}));
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendStatusRequest failed: {ex.Message}");
		}
	}

#if VTMP_LIVETEST
	/// <summary>Стенд: переспросить исход последней операции, не дожидаясь двух минут молчания хоста.</summary>
	internal static void AskLastStatus()
	{
		SendStatusRequest(ModEntry.Net, _nextRequestId);
	}
#endif

	public static void ResetClient()
	{
		lock (PendingOps)
		{
			PendingOps.Clear();
		}
		lock (PendingRemovals)
		{
			PendingRemovals.Clear();
		}
		lock (PendingTrackRebuilds)
		{
			PendingTrackRebuilds.Clear();
		}
		_dialogOpen = false;
	}

	public static bool ShouldBlockLocalRemoval(Building building)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || net.IsHost)
			{
				return false;
			}
			if (DemolitionSync.SuppressSend)
			{
				return false;
			}
			if (RegionOpening.Active)
			{
				return true;
			}
			if (TNT_Explode_Patch.Applying)
			{
				return false;
			}
			if (TrackBuildSync.BuildingTracks)
			{
				return false;
			}
			if (!CompanyRegistry.IsSeparate)
			{
				return false;
			}
			if (building == null || !building.IsBuilt)
			{
				return false;
			}
			if (_dialogOpen)
			{
				// диалог — IMGUI-модал и инструменты игры не отключает: раньше снос
				// молча терялся (блокировка без очереди и уведомления). Ставим в
				// очередь — уйдёт хосту, когда диалог закроется и не останется
				// ждущих операций
				lock (PendingRemovals)
				{
					PendingRemovals.Add(building);
				}
				return true;
			}
			lock (PendingRemovals)
			{
				PendingRemovals.Add(building);
			}
			return true;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("RemovalFlow.ShouldBlockLocalRemoval", swallowed);
			return false;
		}
	}

	public static void ClientTick()
	{
		try
		{
			ManageTimeouts();
			if (_dialogOpen || HasPendingOp)
			{
				return;
			}
			// отложенные перестройки путей — вперёд очереди сноса: их локальная
			// постройка уже применена оптимистично и не должна ждать разбора
			// длинной очереди сноса
			if (TrySendDeferredTrackRebuild())
			{
				// одна операция в полёте — остальное следующими тиками
				return;
			}
			Building[] buildings = null;
			lock (PendingRemovals)
			{
				if (PendingRemovals.Count == 0)
				{
					return;
				}
				buildings = PendingRemovals.ToArray();
			}
			var net = ModEntry.Net;
			// дроп-гард SendToHost — и здесь, до сборки пакета: при заморозке/без
			// коннекта очередь не снимается, и полный JSON сноса пересобирался бы
			// каждый кадр (сам SendAnalysis вернул бы false уже после сериализации)
			if (net == null || !net.IsActive || net.IsHost || !CanSendToHost(net))
			{
				return;
			}
			if (buildings.Length > RemovalFlow.MaxRemovalTargets)
			{
				// десятки тысяч «сносов» набираются не от действий игрока, а от побочных удалений (расчистка под
				// здания, применение чужих событий): такой пакет вешает хост — отбрасываем, а не шлём
				MpLog.Info($"REMOVAL-REQ dropped: {buildings.Length} target(s) exceeds {RemovalFlow.MaxRemovalTargets}");
				lock (PendingRemovals)
				{
					PendingRemovals.Clear();
				}
				// локальные удаления были отменены и хосту не ушли — сверяем мир, как на соседних путях отказа
				ModEntry.NotifyStatic(MpStrings.Get("mp_removal_too_many", RemovalFlow.MaxRemovalTargets));
				RequestWorldReconciliation();
				return;
			}
			// порциями: анализ на хосте стоит ~5 мс на цель на главном потоке; следующая порция уйдёт,
			// когда хост ответит на эту (SendAnalysis не шлёт, пока есть ожидающая операция)
			if (buildings.Length > RemovalChunkSize)
			{
				Array.Resize(ref buildings, RemovalChunkSize);
			}
			var refs = new List<BuildingRefDto>(buildings.Length);
			for (int i = 0; i < buildings.Length; i++)
			{
				if (buildings[i] != null)
				{
					refs.Add(BuildCapture.RefOf(buildings[i]));
				}
			}
			if (refs.Count == 0)
			{
				// сноситься нечему: весь снимок — уже уничтоженные (fake-null) куски.
				// Раньше выход до очистки оставлял их в очереди навсегда, и ClientTick
				// переснапшотил этот мёртвый батч каждый тик
				lock (PendingRemovals)
				{
					PendingRemovals.RemoveAll(dead => dead == null);
				}
				return;
			}
			var message = new NetMessage
			{
				Type = MsgType.DemolishConfirmed,
				Obstacles = refs.ToArray(),
				// схема DemolitionSync (player << 40): 24-битный сдвиг после ~16,7М
				// операций заходил битами счётчика на биты игрока и коллидил id
				// в общем дедупе сносов. Бит 32 — отдельное пространство этого
				// батч-счётчика: дедуп общий с прямыми сносами того же игрока,
				// равные значения двух независимых счётчиков не должны склеивать
				// чужие операции
				OperationId = PlanOperationId(MultiplayerState.MyPlayerId, Interlocked.Increment(ref _demolishPlanOpCounter))
			};
			if (!SendAnalysis(net, 0, MpJson.Serialize(message)))
			{
				return;
			}
			MpLog.Info($"REMOVAL-REQ: {refs.Count} target(s), analysis requested");
			lock (PendingRemovals)
			{
				// снимаем только отправленную порцию, остальное ждёт своей очереди
				for (int i = 0; i < buildings.Length; i++)
				{
					PendingRemovals.Remove(buildings[i]);
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"RemovalFlow.ClientTick failed: {ex.Message}");
		}
	}

	public static void SendTrackRebuildAnalysis(NetMessage trackBuildMsg, TrackSegmentDto[] removedSegments)
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && !net.IsHost)
			{
				var payloadJson = MpJson.Serialize(trackBuildMsg);
				// контур занят (или только что занялся) — раньше payload уходил прямым
				// TrackBuildConfirmed мимо анализа: задетые маршруты не показывались
				// игроку диалогом. Ставим в очередь — ClientTick отправит его анализом,
				// когда контур освободится
				if (_dialogOpen || HasPendingOp || !SendAnalysis(net, RemovalPlanStore.KindTrackRebuild, payloadJson))
				{
					lock (PendingTrackRebuilds)
					{
						PendingTrackRebuilds.Add(payloadJson);
					}
					MpLog.Info(
						$"REMOVAL-REQ deferred: track rebuild {removedSegments?.Length ?? 0} segment(s), removal circuit busy");
				}
				else
				{
					MpLog.Info($"REMOVAL-REQ: track rebuild {removedSegments?.Length ?? 0} segment(s), analysis requested");
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendTrackRebuildAnalysis failed: {ex.Message}");
		}
	}

	private static bool TrySendDeferredTrackRebuild()
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			return false;
		}
		string payloadJson = null;
		lock (PendingTrackRebuilds)
		{
			if (PendingTrackRebuilds.Count > 0)
			{
				payloadJson = PendingTrackRebuilds[0];
			}
		}
		if (payloadJson == null)
		{
			return false;
		}
		if (!SendAnalysis(net, RemovalPlanStore.KindTrackRebuild, payloadJson))
		{
			// контур снова занялся между проверкой и отправкой — следующим тиком
			return false;
		}
		lock (PendingTrackRebuilds)
		{
			PendingTrackRebuilds.RemoveAt(0);
		}
		MpLog.Info("REMOVAL-REQ: deferred track rebuild, analysis requested");
		return true;
	}

	// Зеркало тихих дропов SendToHost (он void и не сообщает об утечке): кадр без
	// коннекта к хосту («no host connection») и команда замороженного клиента
	// (линк потерян, WrapCommand → null) выбрасываются молча (NetSession.Send.cs).
	// Отправка анализа в этих состояниях обязана быть «не отправлена», а не
	// молча потеряна
	private static bool CanSendToHost(NetSession net)
	{
		return net.HasAudience() && !MultiplayerState.ClientFrozen;
	}

	private static bool SendAnalysis(NetSession net, byte kind, string payloadJson)
	{
		// op, созданная под заведомо дропнутую отправку, ждала бы ответа
		// HostPlanTtl + ResponseGrace (~150 с), гася контур (HasPendingOp) и
		// кончаясь сдачей поллинга с полной сверкой мира. false — «не отправлено»:
		// вызывающие оставят очередь и повторят следующим тиком
		if (!CanSendToHost(net))
		{
			return false;
		}
		lock (PendingOps)
		{
			if (PendingOps.Count > 0)
			{
				return false;
			}
			int requestId = ++_nextRequestId;
			var op = new PendingOp
			{
				Kind = kind,
				PayloadJson = payloadJson,
				State = PendingOpState.AwaitingAnalysis,
				Stamp = NowStamp
			};
			PendingOps[requestId] = op;
			SendAnalysisRequest(net, requestId, op);
			return true;
		}
	}

	private static (int Count, List<string> Names) TargetSummaryOf(PendingOp op)
	{
		var names = new List<string>();
		if (op == null || op.Kind != RemovalPlanStore.KindDemolish || string.IsNullOrEmpty(op.PayloadJson))
		{
			return (0, names);
		}
		try
		{
			var payload = MpJson.Deserialize<NetMessage>(op.PayloadJson);
			if (payload == null || payload.Obstacles == null)
			{
				return (0, names);
			}
			for (int i = 0; i < payload.Obstacles.Length; i++)
			{
				var building = payload.Obstacles[i] != null ? BuildCapture.FindByRef(payload.Obstacles[i]) : null;
				if (building == null)
				{
					continue;
				}
				string name = building.DisplayName;
				if (!string.IsNullOrWhiteSpace(name))
				{
					names.Add(name);
				}
			}
			return (payload.Obstacles.Length, names);
		}
		catch (Exception swallowed)
		{
			MpLog.Info($"RemovalFlow.TargetSummaryOf failed: {swallowed.Message}");
			return (0, names);
		}
	}

	public static void OnRemovalPlan(NetMessage msg)
	{
		try
		{
			var report = ParseReport(msg.ReportJson);
			if (report == null)
			{
				return;
			}
			PendingOp op = null;
			bool pendingRequestFound;
			lock (PendingOps)
			{
				pendingRequestFound = msg.RequestId != 0 && PendingOps.TryGetValue(msg.RequestId, out op);
			}
			if (pendingRequestFound)
			{
				NoteSkippedTargets(op, report);
			}
			if (msg.AutoApplied)
			{
				if (pendingRequestFound)
				{
					lock (PendingOps)
					{
						PendingOps.Remove(msg.RequestId);
					}
				}
				return;
			}
			if (report.OutcomeUnknown)
			{
				if (pendingRequestFound)
				{
					lock (PendingOps)
					{
						PendingOps.Remove(msg.RequestId);
					}
					if (op != null && op.Kind == RemovalPlanStore.KindTrackRebuild && !string.IsNullOrEmpty(op.PayloadJson))
					{
						RollbackLocalTrackRebuild(op.PayloadJson);
					}
				}
				MpLog.Info($"REMOVAL-OUTCOME-UNKNOWN: request {msg.RequestId} — rollback local rebuild + world resync");
				RequestWorldReconciliation();
				return;
			}
			if (!pendingRequestFound)
			{
				// op уже завершён (таймаут-отмена AwaitingDecision шлёт CancelPlan и снимает op,
				// сдача поллинга, сброс сессии/мира) — поздний план или повтор не должен
				// открывать окно подтверждения: его ConfirmPlan не найдёт op, AwaitingOutcome
				// не выставится, и исход подтверждения никто не опрашивает. План на хосте
				// закроется по TTL либо уже закрыт нашим cancel
				MpLog.Info($"REMOVAL-PLAN-DROPPED: request {msg.RequestId} finished — late plan {msg.PlanId} ignored");
				return;
			}
			if (msg.PlanId != 0)
			{
				op.PlanId = msg.PlanId;
				op.State = PendingOpState.AwaitingDecision;
				op.Stamp = NowStamp;
			}
			if (report.IsForbidden)
			{
				lock (PendingOps)
				{
					PendingOps.Remove(msg.RequestId);
				}
				RestoreAfterDenial(op);
			}
			_dialogOpen = true;
			var targetSummary = TargetSummaryOf(op);
			RemovalConfirmDialog.Show(report, msg.PlanId, msg.RequestId, op.Kind, targetSummary);
		}
		catch (Exception ex)
		{
			MpLog.Error($"OnRemovalPlan failed: {ex.Message}");
			_dialogOpen = false;
		}
	}

	// Чужое хост пропустил: дальше (окно подтверждения, восстановление) операция — только о своём.
	// Повтор уже полученного плана (PlanId задан) приходит с теми же номерами — второй раз не вычитать
	private static void NoteSkippedTargets(PendingOp op, ReportView report)
	{
		if (op.PlanId != 0 || op.Kind != RemovalPlanStore.KindDemolish || report.SkippedTargets == null || report.SkippedTargets.Count == 0)
		{
			return;
		}
		var payload = DeserializePayload(op.PayloadJson);
		if (payload != null)
		{
			DropTargets(payload, report.SkippedTargets);
			op.PayloadJson = MpJson.Serialize(payload);
		}
		MpLog.Info($"REMOVAL-SKIP: host kept {report.SkippedTargets.Count} target(s) of others");
		if (!report.IsForbidden)
		{
			ModEntry.NotifyStatic(MpStrings.Get(
				Permissions.PersonalAuthorshipOnly ? "mp_removal_skipped_personal" : "mp_removal_skipped", report.SkippedTargets.Count));
		}
	}

	// Хост запретил операцию: вернуть локальный мир к виду до неё
	private static void RestoreAfterDenial(PendingOp op)
	{
		if (op.Kind == RemovalPlanStore.KindTrackRebuild && !string.IsNullOrEmpty(op.PayloadJson))
		{
			RollbackLocalTrackRebuild(op.PayloadJson);
		}
		// coop-снос оптимистичен — объект уже удалён локально, хост
		// запретил (поезд на пути и т.п.): без восстановления клиент жил без
		// объекта до сверки флота. Запрашиваем адресный ресинк целей
		if (op.Kind == RemovalPlanStore.KindDemolish && !string.IsNullOrEmpty(op.PayloadJson))
		{
			try
			{
				var inner = MpJson.Deserialize<NetMessage>(op.PayloadJson);
				if (inner != null && inner.Obstacles != null)
				{
					for (int oi = 0; oi < inner.Obstacles.Length; oi++)
					{
						BuildingResyncRequests.Request(inner.Obstacles[oi], "coop removal rejected");
					}
				}
			}
			catch (Exception exResync)
			{
				MpLog.Error($"RemovalFlow: refused removal not restored: {exResync.Message}");
			}
		}
	}

	/// <summary>Хост отверг сам запрос (анализ или подтверждение), плана в ответ не будет.
	/// «Слишком часто» — не вердикт: тот же запрос повторяется, пока у хоста не откроется окно.
	/// Любой другой отказ снимает операцию с откатом. Раньше отказ не доходил сюда вовсе:
	/// операция ждала план 150 с, и все следующие сносы гостя стояли за ней.
	/// Возвращает номер назначенного повтора; 0 = повтора не будет.</summary>
	internal static int OnRequestRejected(NetMessage request, string reasonId)
	{
		PendingOp op;
		bool retry;
		lock (PendingOps)
		{
			if (request == null || !PendingOps.TryGetValue(request.RequestId, out op))
			{
				return 0;
			}
			var awaited = request.Type == MsgType.RemovalConfirm ? PendingOpState.AwaitingOutcome : PendingOpState.AwaitingAnalysis;
			if (op.State != awaited)
			{
				return 0;
			}
			// сводка исходов причины не несёт (null): повтор получит отказ уже с причиной
			retry = (reasonId == null || reasonId == "removal_rate_limited") && op.Retries < MaxRequestRetries;
			if (retry)
			{
				op.Retries++;
				op.State = PendingOpState.WaitingRetry;
				op.Stamp = NowStamp;
			}
			else
			{
				PendingOps.Remove(request.RequestId);
			}
		}
		if (retry)
		{
			MpLog.Info($"REMOVAL-RETRY: request {request.RequestId} refused as too frequent, attempt {op.Retries}/{MaxRequestRetries}");
			return op.Retries;
		}
		MpLog.Info($"REMOVAL-REJECTED: request {request.RequestId} ({reasonId ?? "no reason"}) — removed from the queue");
		RestoreAfterDenial(op);
		return 0;
	}

	private static void ResendRequest(NetSession net, int requestId, PendingOp op)
	{
		if (op.PlanId != 0)
		{
			ConfirmPlan(op.PlanId, requestId);
			return;
		}
		op.State = PendingOpState.AwaitingAnalysis;
		op.Stamp = NowStamp;
		SendAnalysisRequest(net, requestId, op);
	}

	private static void SendAnalysisRequest(NetSession net, int requestId, PendingOp op)
	{
		net.SendToHost(MpJson.Serialize(new NetMessage
		{
			Type = MsgType.RemovalAnalysisRequest,
			RemovalKind = op.Kind,
			PayloadJson = op.PayloadJson,
			RequestId = requestId,
			JoinNonce = MultiplayerState.ClientJoinNonce
		}));
	}

	public static void DialogClosed()
	{
		_dialogOpen = false;
	}

	public static void ConfirmPlan(int planId, int requestId)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive)
			{
				return;
			}
			lock (PendingOps)
			{
				if (requestId != 0 && PendingOps.TryGetValue(requestId, out var op))
				{
					op.State = PendingOpState.AwaitingOutcome;
					op.Stamp = NowStamp;
				}
			}
			net.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.RemovalConfirm,
				PlanId = planId,
				RequestId = requestId,
				JoinNonce = MultiplayerState.ClientJoinNonce
			}));
		}
		catch (Exception ex)
		{
			MpLog.Error($"ConfirmPlan failed: {ex.Message}");
		}
	}

	public static void CancelPlan(int planId, int requestId)
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive)
			{
				net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.RemovalCancel,
					PlanId = planId,
					RequestId = requestId,
					JoinNonce = MultiplayerState.ClientJoinNonce
				}));
			}
			if (requestId != 0)
			{
				lock (PendingOps)
				{
					if (PendingOps.TryGetValue(requestId, out var op))
					{
						PendingOps.Remove(requestId);
						if (op.Kind == RemovalPlanStore.KindTrackRebuild && !string.IsNullOrEmpty(op.PayloadJson))
						{
							RollbackLocalTrackRebuild(op.PayloadJson);
						}
					}
				}
			}
			MpLog.Info($"REMOVAL-CANCEL: plan {planId} request {requestId}");
		}
		catch (Exception ex)
		{
			MpLog.Error($"CancelPlan failed: {ex.Message}");
		}
	}

	private static void RollbackLocalTrackRebuild(string payloadJson)
	{
		try
		{
			var command = MpJson.Deserialize<NetMessage>(payloadJson);
			if (command == null || command.TrackSegments == null || command.TrackSegments.Length == 0)
			{
				return;
			}
			bool suppressSend = DemolitionSync.SuppressSend;
			DemolitionSync.SuppressSend = true;
			try
			{
				TrackSync.RemoveSegmentsPublic(command.TrackSegments);
				if (command.RemovedSegments != null && command.RemovedSegments.Length != 0)
				{
					TrackSync.BuildSegments(command.RemovedSegments, command.TrackKind, Company.Current, charge: false);
				}
				// откат высот — ПОСЛЕДНИМ (пересборка снесённых кусков не должна выравнивать
				// клетки заново): до-операционные высоты лежат под OperationId команды
				TrackBuildSync.RestoreFlattenFor(command.OperationId);
				RestoreRemovedSegmentOwners(command.RemovedSegments);
				MpLog.Info(
					$"REMOVAL-ROLLBACK: local track rebuild reverted (built={command.TrackSegments.Length} "
						+ $"restored={command.RemovedSegments?.Length ?? 0})");
			}
			finally
			{
				DemolitionSync.SuppressSend = suppressSend;
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"RollbackLocalTrackRebuild failed: {ex.Message}");
		}
	}

	// BuildSegments строит восстановленные куски компанией игрока (built.Company = company
	// у каждого построенного): чужие куски, снесённые оптимистичной перестройкой, возвращаются
	// своему владельцу из захвата TrackBuildSync.Begin — без этого владение расходилось с
	// хостом навсегда (адресный ресинк владельца уже стоящего совпавшего куска не исправляет)
	private static void RestoreRemovedSegmentOwners(TrackSegmentDto[] removedSegments)
	{
		// payload без сносимых кусков (обычная отвергнутая постройка) — вызов идёт
		// и для него: без проверки NRE гасил штатный Info-лог отката ложным Error
		if (removedSegments == null)
		{
			return;
		}
		for (int i = 0; i < removedSegments.Length; i++)
		{
			var removed = removedSegments[i];
			if (removed == null || removed.CompanyId == 0)
			{
				continue;
			}
			try
			{
				var owner = CompanyResolver.Resolve(removed.CompanyId);
				if (owner == null)
				{
					// компания ещё не известна клиенту: кусок остаётся как восстановился —
					// снести его только из-за неизвестного имени владельца было бы хуже
					MpLog.Info($"REMOVAL-ROLLBACK: owner company {removed.CompanyId} of restored segment unknown — keeps current owner");
					continue;
				}
				var restored = BuildCapture.FindByRef(removed.ToBuildingRef());
				if (restored == null)
				{
					// кусок не восстановился — почему, уже написал лог сборки (BuildSegments);
					// оставляем след, что владение этому куску не возвращено
					MpLog.Dbg($"REMOVAL-ROLLBACK: segment @ {removed.X},{removed.Z} not found — owner {removed.CompanyId} not returned");
					continue;
				}
				if (restored.Company != owner)
				{
					restored.Company = owner;
					MpLog.Info($"REMOVAL-ROLLBACK: restored segment returned to '{owner.Name}'");
				}
			}
			catch (Exception exOwner)
			{
				MpLog.Error($"RestoreRemovedSegmentOwners failed for one segment: {exOwner.Message}");
			}
		}
	}

	/// <summary>Прямой (не-анализ) reject TrackBuildConfirmed от хоста: клиент
	/// построил оптимистично локально — откатить (сегменты снести, снесённое
	/// восстановить). Раньше прямой reject не откатывал ничего: высоты оставались
	/// изменёнными навсегда, мосты убирал только fleet ≥30с.</summary>
	public static void OnDirectTrackRejected(string commandJson)
	{
		try
		{
			if (string.IsNullOrEmpty(commandJson))
			{
				return;
			}
			var command = MpJson.Deserialize<NetMessage>(commandJson);
			if (command == null || command.TrackSegments == null && command.RemovedSegments == null)
			{
				return;
			}
			MpLog.Info("REMOVAL: TrackBuildConfirmed rejected by host — rolling back optimistic local build");
			RollbackLocalTrackRebuild(commandJson);
		}
		catch (Exception ex)
		{
			MpLog.Error($"OnDirectTrackRejected failed: {ex.Message}");
		}
	}
}
