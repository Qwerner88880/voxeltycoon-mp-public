using System;
using System.Collections.Generic;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;
// Снос с подтверждением, хост: анализ последствий, выдача плана, применение подтверждённого.
public static partial class RemovalFlow
{
	internal static Action<NetMessage> ApplyDemolishPayload;

	internal static Action<NetMessage> ApplyTrackRebuildPayload;

	// максимум целей в одном запросе на анализ/снос; больше — отказ (клиент режет то же число на своей стороне)
	private const int MaxRemovalTargets = 3000;

	private const int MaxTrackPiecesPerRequest = 20000;

	public static void OnAnalysisRequest(NetMessage msg, int peerKey)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost)
			{
				return;
			}
			if (!HostRequestThrottle.Allow(peerKey, HostRequestThrottle.RemovalAnalysis, 10f))
			{
				MpOpContext.Reject("removal_rate_limited");
				return;
			}
			// nonce для исходов и планов — канонический из реестра пира по peerKey соединения,
			// а не из сообщения: Complete при planId=0 не сверяет владение nonce (ключ
			// «epoch:nonce:requestId» берётся как есть), и чужой nonce позволял подсунуть
			// жертве ложный исход её ожидающего request'а. Честному клиенту неощутимо:
			// его команды несут тот же ClientJoinNonce, что зарегистрирован за ним входом
			var peerNonce = HostPeerRegistry.Find(peerKey)?.JoinNonce;
			var payload = DeserializePayload(msg.PayloadJson);
			if (payload == null)
			{
				SendRejectedPlan(net, peerKey, "apply_error: bad payload", msg.RequestId, msg.RemovalKind);
				return;
			}
			// защита хоста: снос десятков тысяч объектов за один запрос (88 тыс. в логе 15.10) считался на
			// главном потоке минутами, и игра хоста зависала/закрывалась. Лимит — на размер запроса.
			// сносимое — общий лимит; строящиеся куски пути — свой, повыше: у честного клиента они совпадают
			// с уже стоящими и почти ничего не стоят, но каждый всё равно ищется на главном потоке
			int requested = (payload.Obstacles?.Length ?? 0) + (payload.RemovedSegments?.Length ?? 0);
			int trackPieces = payload.TrackSegments?.Length ?? 0;
			if (RejectIfTooLarge(net, peerKey, msg.RequestId, msg.RemovalKind, requested > MaxRemovalTargets || trackPieces > MaxTrackPiecesPerRequest,
				$"{requested} target(s), {trackPieces} track piece(s)"))
			{
				return;
			}
			byte kind = KindOf(payload);
			if (msg.RemovalKind != kind)
			{
				// Внешний RemovalKind — часть контракта: клиент выбирает по нему вид
				// диалога/отката. Подмена вида (снос в перестройку) расходилась с тем,
				// что реально исполнит вложенный payload.
				MpLog.Info($"REMOVAL-ANALYSIS: removal kind mismatch outer={msg.RemovalKind} payload={kind} — reject");
				RemovalPlanStore.Complete(0, ApplyResult.Rejected, msg.RequestId, peerNonce, peerKey);
				SendRejectedPlan(net, peerKey, "apply_error: bad payload", msg.RequestId, msg.RemovalKind);
				MpOpContext.Reject("apply_error");
				return;
			}
			string nestedDenied = NestedPayloadDeniedReason(payload, kind, out string nestedReportReason);
			if (nestedDenied != null)
			{
				// право/лимиты/миграция — по ФАКТИЧЕСКОМУ payload (TrackBuildConfirmed →
				// Tracks, caps TrackBuildConfirmed), а не по внешнему типу команды (Demolish).
				// До CollectTargetsFromPayload/ValidateRemoval: вложенные массивы не должны
				// успевать делать дорогую работу до отказа.
				MpLog.Info($"REMOVAL-ANALYSIS: nested payload denied ({nestedReportReason})");
				RemovalPlanStore.Complete(0, ApplyResult.Rejected, msg.RequestId, peerNonce, peerKey);
				SendRejectedPlan(net, peerKey, nestedReportReason, msg.RequestId, msg.RemovalKind);
				MpOpContext.Reject(nestedDenied);
				return;
			}
			var actor = MpOpContext.ActorCompany();
			var skipped = SkipForeignTargets(payload, actor);
			string payloadJson = MpJson.Serialize(payload);
			var targets = CollectTargetsFromPayload(payload);
			// дорогая часть — проверка каждой цели (~5 мс): лимит и на то, что реально собралось. Несовпавшие
			// куски пути становятся целями, и подделанный запрос иначе мог набрать их десятки тысяч
			if (RejectIfTooLarge(net, peerKey, msg.RequestId, msg.RemovalKind, targets.Count > MaxRemovalTargets, $"{targets.Count} collected target(s)"))
			{
				return;
			}
			if (CompanyRegistry.IsSeparate && actor == null
				&& (targets.Count > 0 || RebuildCarriesMutations(kind, payload)))
			{
				// актор не резолвится: не отдавать отчёт как будто ограничений нет
				MpLog.Info("REMOVAL-ANALYSIS: actor unresolved — reject");
				// внешний msg.RequestId (по нему клиент нашёл PendingOp при отправке) —
				// внутренний netMessage.RequestId у payload из ClientTick не заполнен,
				// клиент не находил операцию и висел до таймаута
				SendRejectedPlan(net, peerKey, "no_company_assignment", msg.RequestId, msg.RemovalKind);
				return;
			}
			var report = OperationImpact.ValidateRemoval(targets, actor);
			report.SkippedTargets.AddRange(skipped);
			if (report.IsForbidden)
			{
				MpLog.Info($"REMOVAL-DENIED: {string.Join("; ", report.ForbiddenReasons.ToArray())}");
				RemovalPlanStore.Complete(0, ApplyResult.Rejected, msg.RequestId, peerNonce, peerKey);
				SendPlan(net, peerKey, 0, report, autoApplied: false, kind, msg.RequestId);
			}
			else if (!report.HasConsequences)
			{
				if (kind == RemovalPlanStore.KindTrackRebuild && !TrackFloodGuard.TryConsumeNested(peerKey, payload))
				{
					// anti-flood, который раньше стоял только в HandleCase_TrackBuildConfirmed:
					// RemovalAnalysisRequest его обходил. Тратим ведро только в момент
					// применения (не на анализе плана), чтобы большой план не оплачивался дважды.
					MpLog.Info("REMOVAL-AUTO-APPLY: track_rate_limited");
				RemovalPlanStore.Complete(0, ApplyResult.Rejected, msg.RequestId, peerNonce, peerKey);
					SendRejectedPlan(net, peerKey, "track_rate_limited", msg.RequestId, msg.RemovalKind);
					MpOpContext.Reject("track_rate_limited");
					return;
				}
				var applyResult = ApplyPayloadChecked(kind, payloadJson);
				RemovalPlanStore.Complete(0, applyResult, msg.RequestId, peerNonce, peerKey);
				if (applyResult == ApplyResult.Applied)
				{
					JournalPayloadForReplay(payloadJson);
					SendPlan(net, peerKey, 0, report, autoApplied: true, kind, msg.RequestId);
					return;
				}
				MpLog.Info($"REMOVAL-AUTO-APPLY result {applyResult}");
				report.IsForbidden = true;
				report.ForbiddenReasons.Add($"apply_error: {applyResult.ToString().ToLowerInvariant()}");
				SendPlan(net, peerKey, 0, report, autoApplied: false, kind, msg.RequestId);
			}
			else
			{
				var plan = RemovalPlanStore.Create(peerKey, actor?.Guid, kind,
					payloadJson, RefsOf(targets), report, msg.RequestId, peerNonce);
				MpLog.Info($"REMOVAL-PLAN {plan.PlanId}: {report.Describe()}");
				SendPlan(net, peerKey, plan.PlanId, report, autoApplied: false, kind, msg.RequestId);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"OnAnalysisRequest failed: {ex.Message}");
			// без ответа pending op клиента висит до таймаута и поллов (~160 c),
			// глуша весь контур сноса: честно отвечаем «исход неизвестен» —
			// клиент откатит оптимистичную постройку и запросит сверку мира
			try
			{
				var net = ModEntry.Net;
				if (msg != null && net != null && net.IsActive && net.IsHost)
				{
					SendOutcomeUnknown(net, peerKey, msg.RequestId, msg.RemovalKind);
				}
			}
			catch (Exception exSilent)
			{
				MpLog.Dbg($"OnAnalysisRequest: outcome-unknown send failed: {exSilent.Message}");
			}
		}
	}

	// Одна чужая лаборатория в выделении отменяла снос всех остальных объектов гостя. Чужое по-прежнему
	// не сносится, но теперь выпадает из запроса, а своё идёт дальше с теми же проверками
	private static List<int> SkipForeignTargets(NetMessage payload, CompanyRecord actor)
	{
		if (payload.Type != MsgType.DemolishConfirmed || payload.Obstacles == null)
		{
			return new List<int>();
		}
		var skipped = ForeignTargets(BuildCapture.FindByRefs(payload.Obstacles), target => OwnershipPolicy.CanModify(actor, target));
		if (skipped.Count > 0)
		{
			MpLog.Info($"REMOVAL-SKIP: {skipped.Count} of {payload.Obstacles.Length} target(s) belong to others");
			DropTargets(payload, skipped);
		}
		return skipped;
	}

	private static bool RejectIfTooLarge(NetSession net, int peerKey, int requestId, byte kind, bool tooLarge, string what)
	{
		if (!tooLarge)
		{
			return false;
		}
		MpLog.Info($"REMOVAL-ANALYSIS: {what} over the limit — reject");
		SendRejectedPlan(net, peerKey, "removal_too_large", requestId, kind);
		return true;
	}

	// Ремоувал-перестройка путей при нерезолвленном акторе применителем не
	// выполняется вовсе (ModEntry.Lifecycle только логирует отказ, без флагов),
	// а auto-apply рапортует Applied — клиент не откатывает оптимистичную
	// постройку. Считаем мутацию в payload требующей актора даже при пустых
	// targets (несовпавших стоящих кусках). Демолиш без найденных целей —
	// не мутация: сносить нечего, целевое состояние уже достигнуто.
	private static bool RebuildCarriesMutations(byte kind, NetMessage payload)
	{
		return kind == RemovalPlanStore.KindTrackRebuild && payload != null
			&& ((payload.TrackSegments?.Length ?? 0) + (payload.RemovedSegments?.Length ?? 0)) > 0;
	}

	private static void AddOnce(List<Building> buildings, HashSet<Building> added, Building building)
	{
		if (added.Add(building))
		{
			buildings.Add(building);
		}
	}

	private static List<Building> CollectTargetsFromPayload(NetMessage payload)
	{
		var buildings = new List<Building>();
		// проверка «уже добавлен» — по множеству, а не перебором растущего списка (O(n²) на подделанном запросе)
		var added = new HashSet<Building>();
		// Один батч-резолв на каждый массив вместо FindByRef на элемент: FindByRef
		// — полная копия списка зданий мира, и 20k TrackSegments давали 20k проходов
		// по всему миру в одном запросе (управляемое зависание главного потока хоста).
		if (payload.Type == MsgType.DemolishConfirmed && payload.Obstacles != null)
		{
			var found = BuildCapture.FindByRefs(payload.Obstacles);
			for (int i = 0; i < found.Length; i++)
			{
				if (found[i] != null)
				{
					AddOnce(buildings, added, found[i]);
				}
			}
		}
		else if (payload.Type == MsgType.TrackBuildConfirmed)
		{
			if (payload.RemovedSegments != null && payload.RemovedSegments.Length > 0)
			{
				var removedRefs = new BuildingRefDto[payload.RemovedSegments.Length];
				for (int i = 0; i < payload.RemovedSegments.Length; i++)
				{
					var segment = payload.RemovedSegments[i];
					if (segment != null)
					{
						removedRefs[i] = new BuildingRefDto
						{
							AssetId = segment.AssetId,
							X = segment.X,
							Y = segment.Y,
							Z = segment.Z,
							Rotation = segment.Rotation
						};
					}
				}
				var removedFound = BuildCapture.FindByRefs(removedRefs);
				for (int i = 0; i < removedFound.Length; i++)
				{
					if (removedFound[i] != null)
					{
						AddOnce(buildings, added, removedFound[i]);
					}
				}
			}
			if (payload.TrackSegments != null && payload.TrackSegments.Length > 0)
			{
				var segmentRefs = new BuildingRefDto[payload.TrackSegments.Length];
				for (int i = 0; i < payload.TrackSegments.Length; i++)
				{
					var segmentRef = payload.TrackSegments[i];
					if (segmentRef != null)
					{
						segmentRefs[i] = new BuildingRefDto
						{
							AssetId = segmentRef.AssetId,
							X = segmentRef.X,
							Y = segmentRef.Y,
							Z = segmentRef.Z,
							Rotation = segmentRef.Rotation
						};
					}
				}
				var segmentFound = BuildCapture.FindByRefs(segmentRefs);
				for (int i = 0; i < segmentFound.Length; i++)
				{
					var segmentBuilding = segmentFound[i];
					if (segmentBuilding != null
						&& payload.TrackSegments[i] != null
						&& !TrackSync.SegmentMatches(segmentBuilding, payload.TrackSegments[i]))
					{
						AddOnce(buildings, added, segmentBuilding);
					}
				}
			}
		}
		return buildings;
	}

	public static void OnConfirm(NetMessage msg, int peerKey)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost)
			{
				return;
			}
			if (!HostRequestThrottle.Allow(peerKey, HostRequestThrottle.RemovalConfirm, 5f))
			{
				MpOpContext.Reject("removal_rate_limited");
				return;
			}
			var plan = RemovalPlanStore.Get(msg.PlanId, peerKey);
			if (plan == null)
			{
				if (RemovalPlanStore.TryGetOutcome(msg.PlanId, out var outcome))
				{
					if (outcome == ApplyResult.Applied)
					{
						MpLog.Info($"REMOVAL-CONFIRM duplicate of applied plan {msg.PlanId}, ignoring");
					}
					else
					{
						SendRejectedPlan(net, peerKey, $"apply_error: {outcome.ToString().ToLowerInvariant()}", msg.RequestId);
					}
				}
				else
				{
					SendOutcomeUnknown(net, peerKey, msg.RequestId);
				}
				return;
			}
			var actor = string.IsNullOrEmpty(plan.ActorGuid) ? null : CompanyRegistry.ByGuid(plan.ActorGuid);
			var payload = DeserializePayload(plan.PayloadJson);
			if (payload == null || KindOf(payload) != plan.Kind)
			{
				// план мог быть создан до смены формата/подмены: Kind плана и payload
				// обязаны совпадать, иначе исполнился бы не тот применитель
				MpLog.Info($"REMOVAL-CONFIRM plan {plan.PlanId}: bad payload/kind mismatch — reject");
				RemovalPlanStore.Complete(plan.PlanId, ApplyResult.Rejected, plan.RequestId, plan.JoinNonce);
				SendRejectedPlan(net, peerKey, "apply_error: bad payload", plan.RequestId, plan.Kind);
				MpOpContext.Reject("apply_error");
				return;
			}
			string confirmNestedDenied = NestedPayloadDeniedReason(payload, plan.Kind, out string confirmReportReason);
			if (confirmNestedDenied != null)
			{
				// подтверждение плана исполняет тот же вложенный payload: право Tracks и
				// лимиты проверяются заново (право могли отозвать после анализа).
				MpLog.Info($"REMOVAL-CONFIRM plan {plan.PlanId}: nested payload denied ({confirmReportReason})");
				RemovalPlanStore.Complete(plan.PlanId, ApplyResult.Rejected, plan.RequestId, plan.JoinNonce);
				SendRejectedPlan(net, peerKey, confirmReportReason, plan.RequestId, plan.Kind);
				MpOpContext.Reject(confirmNestedDenied);
				return;
			}
			var targets = CollectTargetsFromPayload(payload);
			if (CompanyRegistry.IsSeparate && actor == null
				&& (targets.Count > 0 || RebuildCarriesMutations(plan.Kind, payload)))
			{
				MpLog.Info($"REMOVAL-CONFIRM: actor unresolved ({plan.ActorGuid ?? "<null>"}) — reject");
				// раньше тихий return: клиент ждал исхода до таймаута, план занимал слот стора
				RemovalPlanStore.Complete(plan.PlanId, ApplyResult.Rejected, plan.RequestId, plan.JoinNonce, plan.PeerKey);
				SendRejectedPlan(net, peerKey, "no_company_assignment", msg.RequestId, plan.Kind);
				MpOpContext.Reject("no_company_assignment");
				return;
			}
			bool planChanged = !SameRefs(plan.Targets, RefsOf(targets));
			var report = OperationImpact.ValidateRemoval(targets, actor);
			if (report.IsForbidden)
			{
				RemovalPlanStore.Complete(plan.PlanId, ApplyResult.Rejected, plan.RequestId, plan.JoinNonce, plan.PeerKey);
				MpLog.Info($"REMOVAL-CONFIRM-DENIED plan {plan.PlanId}: {string.Join("; ", report.ForbiddenReasons.ToArray())}");
				SendPlan(net, peerKey, 0, report, autoApplied: false, plan.Kind, plan.RequestId);
				return;
			}
			if (!planChanged && VersionsChanged(plan))
			{
				planChanged = true;
			}
			if (planChanged
				|| !SameIds(plan.Report.AffectedRouteIds, report.AffectedRouteIds)
				|| !SameStrings(plan.Report.IncompleteReasons, report.IncompleteReasons)
				|| report.IsComplete != plan.Report.IsComplete)
			{
				RemovalPlanStore.Complete(plan.PlanId, ApplyResult.Rejected, plan.RequestId, plan.JoinNonce, plan.PeerKey);
				var revisedPlan = RemovalPlanStore.Create(peerKey, plan.ActorGuid, plan.Kind, plan.PayloadJson, RefsOf(targets),
					report, plan.RequestId, plan.JoinNonce);
				MpLog.Info($"REMOVAL-CHANGED plan {plan.PlanId} -> {revisedPlan.PlanId}: {report.Describe()}");
				SendPlan(net, peerKey, revisedPlan.PlanId, report, autoApplied: false, plan.Kind, plan.RequestId);
			}
			else
			{
				if (plan.Kind == RemovalPlanStore.KindTrackRebuild && !TrackFloodGuard.TryConsumeNested(peerKey, payload))
				{
					MpLog.Info($"REMOVAL-CONFIRM plan {plan.PlanId}: track_rate_limited");
					RemovalPlanStore.Complete(plan.PlanId, ApplyResult.Rejected, plan.RequestId, plan.JoinNonce);
					SendRejectedPlan(net, peerKey, "track_rate_limited", plan.RequestId, plan.Kind);
					MpOpContext.Reject("track_rate_limited");
					return;
				}
				var applyResult = ApplyPayloadChecked(plan.Kind, plan.PayloadJson);
				RemovalPlanStore.Complete(plan.PlanId, applyResult, plan.RequestId, plan.JoinNonce, plan.PeerKey);
				if (applyResult == ApplyResult.Applied)
				{
					JournalPayloadForReplay(plan.PayloadJson);
					MpLog.Info($"REMOVAL-CONFIRMED plan {plan.PlanId} applied");
					SendPlan(net, peerKey, 0, null, autoApplied: true, plan.Kind, plan.RequestId);
					return;
				}
				MpLog.Info($"REMOVAL-CONFIRM plan {plan.PlanId} apply result {applyResult}");
				report.IsForbidden = true;
				report.ForbiddenReasons.Add($"apply_error: {applyResult.ToString().ToLowerInvariant()}");
				SendPlan(net, peerKey, 0, report, autoApplied: false, plan.Kind, plan.RequestId);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"OnConfirm failed: {ex.Message}");
			// без ответа pending op клиента висит в AwaitingOutcome до таймаута и поллов
			// (~160 c), глуша весь контур сноса: честно отвечаем «исход неизвестен» —
			// клиент откатит оптимистичную постройку и запросит сверку мира (как в catch
			// OnAnalysisRequest). Kind по умолчанию: RemovalConfirm вида не несёт, а
			// outcome-unknown на клиенте диалога не открывает — kind берётся из PendingOp
			try
			{
				var net = ModEntry.Net;
				if (msg != null && net != null && net.IsActive && net.IsHost)
				{
					SendOutcomeUnknown(net, peerKey, msg.RequestId);
				}
			}
			catch (Exception exSilent)
			{
				MpLog.Dbg($"OnConfirm: outcome-unknown send failed: {exSilent.Message}");
			}
		}
	}

	public static void OnStatusRequest(NetMessage msg, int peerKey)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost || msg.RequestId == 0)
			{
				return;
			}
			// VT205-06: nonce из запроса — публичное client-поле; статус отдаём только по
			// каноническому nonce пира из HostPeerRegistry. Чужой nonce больше не открывает
			// ни план, ни исход чужого request'а (исходы дополнительно ключуются по peerKey).
			string peerNonce = HostPeerRegistry.Find(peerKey)?.JoinNonce;
			if (string.IsNullOrEmpty(peerNonce))
			{
				MpLog.Info($"REMOVAL-STATUS: peer {peerKey} has no registered nonce — rejected");
				return;
			}
			if (!string.Equals(peerNonce, msg.JoinNonce ?? "", StringComparison.Ordinal))
			{
				MpLog.Info($"REMOVAL-STATUS: peer {peerKey} sent a foreign nonce — using canonical peer nonce");
			}
			var plan = RemovalPlanStore.FindByRequest(peerNonce, msg.RequestId);
			if (plan != null && plan.PeerKey != 0 && plan.PeerKey != peerKey)
			{
				// чужой nonce+requestId не должен отдавать чужой отчёт о сносе
				MpLog.Info(
					$"REMOVAL-STATUS: request {msg.RequestId} plan {plan.PlanId} belongs to peer {plan.PeerKey}, not {peerKey} — rejected");
				plan = null;
			}
			if (plan != null)
			{
				MpLog.Info($"REMOVAL-STATUS: request {msg.RequestId} plan {plan.PlanId} alive — resending report");
				SendPlan(net, peerKey, plan.PlanId, plan.Report, autoApplied: false, plan.Kind, msg.RequestId);
			}
			else if (RemovalPlanStore.TryGetOutcomeByRequest(peerKey, peerNonce, msg.RequestId, out var outcome))
			{
				MpLog.Info($"REMOVAL-STATUS: request {msg.RequestId} outcome {outcome}");
				if (outcome == ApplyResult.Applied)
				{
					SendPlan(net, peerKey, 0, null, autoApplied: true, 0, msg.RequestId);
				}
				else
				{
					SendRejectedPlan(net, peerKey, $"apply_error: {outcome.ToString().ToLowerInvariant()}", msg.RequestId);
				}
			}
			else
			{
				MpLog.Info($"REMOVAL-STATUS: request {msg.RequestId} UNKNOWN outcome — world reconciliation requested");
				SendOutcomeUnknown(net, peerKey, msg.RequestId);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"OnStatusRequest failed: {ex.Message}");
		}
	}

	public static void OnCancel(NetMessage msg, int peerKey)
	{
		try
		{
			if (RemovalPlanStore.Get(msg.PlanId, peerKey) != null)
			{
				string peerNonce = HostPeerRegistry.Find(peerKey)?.JoinNonce;
				if (string.IsNullOrEmpty(peerNonce))
				{
					MpLog.Info($"REMOVAL-CANCEL: peer {peerKey} has no registered nonce — rejected");
					return;
				}
				RemovalPlanStore.Complete(msg.PlanId, ApplyResult.Rejected, msg.RequestId, peerNonce, peerKey);
				MpLog.Info($"REMOVAL-CANCELED plan {msg.PlanId} by peer {peerKey}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"OnCancel failed: {ex.Message}");
		}
	}

	// Право/лимиты/миграция вложенного payload removal-команды. Внешняя команда
	// RemovalAnalysisRequest/RemovalConfirm имеет право Demolish, но исполняет
	// вложенный TrackBuildConfirmed (стройка путей). Раньше право проверялось только
	// по внешнему типу в ModEntry.Dispatch, а caps/flood/mode-guard жили только в
	// HandleCase_TrackBuildConfirmed и не применялись. Возвращает reason-id для
	// MpOpContext.Reject либо null; reportReason — текст отказа для RemovalPlan.
	internal static string NestedPayloadDeniedReason(NetMessage payload, byte kind, out string reportReason)
	{
		reportReason = null;
		if (payload == null || KindOf(payload) != kind)
		{
			reportReason = "apply_error: bad payload";
			return "apply_error";
		}
		if (kind == RemovalPlanStore.KindTrackRebuild)
		{
			if (!Permissions.Tracks)
			{
				reportReason = "no_rights_tracks";
				return "no_rights_tracks";
			}
			if (ModeMigration.MutationsBlocked)
			{
				reportReason = "no_rights_tracks";
				return "no_rights_tracks";
			}
		}
		// те же caps, что у прямой команды TrackBuildConfirmed: FlattenTargets, сумма
		// TrackSegments+RemovedSegments+Bridges+ParentLinks, Flipped-флаги, а для
		// DemolishConfirmed — потолок Obstacles (ReferencePayloadOverCap).
		if (ModEntry.CheckHostCommandGate(payload) != HostCommandGateVerdict.Allowed)
		{
			reportReason = "removal_too_large";
			return "apply_error";
		}
		return null;
	}

	// Краш-реплей: команда анализа/подтверждения сама мутацию не несёт (план живёт в
	// памяти хоста и после рестарта пуст), поэтому рядом с ней в журнал ложится сам
	// payload — сообщение DemolishConfirmed/TrackBuildConfirmed, чьи хендлеры
	// реплей-пригодны (HostApplySide). Seq — тот же, что присвоит команде
	// OperationStreams.Complete (WorldSeq+1): payload встаёт в файл перед командой,
	// реплей применяет payload, а команда тихо гасится нет-гардом. Без этой записи
	// подтверждённый снос откатывался к последнему автосейву.
	private static void JournalPayloadForReplay(string payloadJson)
	{
		if (ModEntry.ReplayingJournal || string.IsNullOrEmpty(payloadJson))
		{
			return;
		}
		OpJournal.Append(OperationStreams.WorldSeq + 1, payloadJson);
	}

	private static ApplyResult ApplyPayloadChecked(byte kind, string payloadJson)
	{		if (string.IsNullOrEmpty(payloadJson))
		{
			return ApplyResult.Failed;
		}
		var payload = DeserializePayload(payloadJson);
		if (payload == null)
		{
			MpLog.Error("ApplyPayloadChecked: bad payload json");
			return ApplyResult.Failed;
		}
		var action = kind == RemovalPlanStore.KindTrackRebuild ? ApplyTrackRebuildPayload : ApplyDemolishPayload;
		if (action == null)
		{
			MpLog.Error($"ApplyPayloadChecked: no applier wired for kind {kind}");
			return ApplyResult.Failed;
		}
		bool handledOk = true;
		try
		{
			action(payload);
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyPayloadChecked: handler exception: {ex.Message}");
			handledOk = false;
			try
			{
				MpOpContext.NotePartialApply($"removal apply exception: {ex.Message}");
			}
			catch (Exception exSilent)
			{
				MpLog.Dbg($"RemovalFlow.ApplyPayloadChecked: MpOpContext.NotePartialApply failed: {exSilent.Message}");
			}
		}
		return MpOpContext.ResolveResult(handledOk);
	}

	// PayloadJson в ответ не кладём: клиент пользуется своей копией payload из PendingOp
	// (её сохранила SendAnalysis при отправке запроса), а план до 3000 целей — сотни КБ JSON,
	// которые статус-поллинг повторял бы каждые 10 с без единого читателя
	private static void SendPlan(NetSession net, int peerKey, int planId, OperationImpact.RemovalReport report, bool autoApplied,
		byte kind, int requestId)
	{
		var message = new NetMessage
		{
			Type = MsgType.RemovalPlan,
			PlanId = planId,
			AutoApplied = autoApplied,
			RemovalKind = kind,
			RequestId = requestId,
			ReportJson = report != null ? SerializeReport(report) : SerializeRejected(null)
		};
		NetSession.SendToPeerKey(peerKey, MpJson.Serialize(message));
	}

	// RemovalKind обязателен в каждом исходе: если op запроса на клиенте уже снят
	// (таймаут/переподключение), вид диалога выбирается по msg.RemovalKind — без него
	// отклонённая перестройка путей показывает титул обычного сноса. В OnAnalysisRequest
	// kind возвращается эхом из конверта запроса (msg.RemovalKind клиента), в OnConfirm —
	// из плана; где план и исход уже стёрты, остаётся KindDemolish
	private static void SendOutcomeUnknown(NetSession net, int peerKey, int requestId,
		byte kind = RemovalPlanStore.KindDemolish)
	{
		var report = new ReportView
		{
			OutcomeUnknown = true
		};
		var response = new NetMessage
		{
			Type = MsgType.RemovalPlan,
			PlanId = 0,
			RemovalKind = kind,
			RequestId = requestId,
			ReportJson = MpJson.Serialize(report)
		};
		NetSession.SendToPeerKey(peerKey, MpJson.Serialize(response));
	}

	private static void SendRejectedPlan(NetSession net, int peerKey, string reason, int requestId,
		byte kind = RemovalPlanStore.KindDemolish)
	{
		var message = new NetMessage
		{
			Type = MsgType.RemovalPlan,
			PlanId = 0,
			RemovalKind = kind,
			RequestId = requestId,
			ReportJson = SerializeRejected(reason)
		};
		NetSession.SendToPeerKey(peerKey, MpJson.Serialize(message));
	}
}
