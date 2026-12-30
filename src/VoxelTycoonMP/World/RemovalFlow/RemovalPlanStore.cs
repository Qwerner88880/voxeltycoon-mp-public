using System;
using System.Collections.Generic;
using System.Diagnostics;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Хост: выданные планы сноса и их исходы, пока клиент не подтвердит или не спросит результат.
public static class RemovalPlanStore
{
	public class Plan
	{
		public int PlanId;

		public int PeerKey;

		public int RequestId;

		public string JoinNonce;

		public string ActorGuid;

		public byte Kind;

		public string PayloadJson;

		public BuildingRefDto[] Targets;

		public OperationImpact.RemovalReport Report;

		public Dictionary<string, ulong> VersionSnapshot = new();

		public long CreatedStamp;
	}

	// вид плана сноса (Plan.Kind, NetMessage.RemovalKind): обычный снос или перестройка путей
	public const byte KindDemolish = 0;

	public const byte KindTrackRebuild = 1;

	private const int MaxPlans = 32;

	// TTL жизни выданного плана (в тиках Stopwatch). Публичный: клиентский контур сноса
	// синхронизирует с ним свой таймаут решения (RemovalFlow.HostPlanTtl) — раньше 120 с
	// задавались в двух файлах и могли разъехаться правкой одного из них
	public static readonly long TtlStopwatchTicks = TimeSpan.FromSeconds(120.0).Ticks / 10000000 * Stopwatch.Frequency;

	// фактическая жизнь плана в сторе — окно клиента плюс запас на доставку в обе стороны
	// (план идёт клиенту, подтверждение — обратно). Окно клиента тикает от ПОЛУЧЕНИЯ плана,
	// а жизнь плана — от создания: при равных окнах подтверждение из конца окна приходило
	// к уже истёкшему плану, Get возвращал null, TryGetOutcome промахивался, и клиент
	// вместо чистого исхода получал OutcomeUnknown с rollback'ом и полной сверкой мира
	private static readonly long PlanLifetimeStopwatchTicks =
		TtlStopwatchTicks + TimeSpan.FromSeconds(30.0).Ticks / 10000000 * Stopwatch.Frequency;

	private static readonly object Gate = new();

	private sealed class State
	{
		public readonly Dictionary<int, Plan> Plans = new();

		public readonly Dictionary<int, ApplyResult> Outcomes = new();

		public readonly Dictionary<int, long> OutcomeStamps = new();

		public readonly Dictionary<string, ApplyResult> OutcomesByRequest = new();

		// порядок вставки для точечной эвикции: Clear() целиком при 64 терял ещё
		// не опрошенные результаты статусов
		public readonly Queue<string> OutcomesByRequestOrder = new();
	}

	private static readonly WorldData<State> World = new(Gate);

	private const int MaxOutcomeRequests = 128;

	private static void StoreOutcomeByRequest(string key, ApplyResult outcome)
	{
		if (!World.Current.OutcomesByRequest.ContainsKey(key))
		{
			World.Current.OutcomesByRequestOrder.Enqueue(key);
		}
		World.Current.OutcomesByRequest[key] = outcome;
		while (World.Current.OutcomesByRequest.Count > MaxOutcomeRequests)
		{
			World.Current.OutcomesByRequest.Remove(World.Current.OutcomesByRequestOrder.Dequeue());
		}
	}

	// живёт весь процесс: повтор номера спутал бы план с планом прошлого мира
	private static int _nextId;

	private static long Now => Stopwatch.GetTimestamp();

	public static Plan Create(int peerKey, string actorGuid, byte kind, string payloadJson, BuildingRefDto[] targets,
		OperationImpact.RemovalReport report, int requestId = 0, string joinNonce = null)
	{
		lock (Gate)
		{
			CleanupExpiredLocked();
			var plan = new Plan
			{
				PlanId = ++_nextId,
				PeerKey = peerKey,
				ActorGuid = actorGuid,
				Kind = kind,
				PayloadJson = payloadJson,
				Targets = targets ?? Array.Empty<BuildingRefDto>(),
				Report = report,
				RequestId = requestId,
				JoinNonce = joinNonce,
				CreatedStamp = Now
			};
			foreach (string versionKey in report.VersionKeys)
			{
				plan.VersionSnapshot[versionKey] = ObjectVersions.Get(versionKey);
			}
			World.Current.Plans[plan.PlanId] = plan;
			while (World.Current.Plans.Count > MaxPlans)
			{
				Plan oldest = null;
				foreach (var candidate in World.Current.Plans)
				{
					if (oldest == null || candidate.Value.CreatedStamp < oldest.CreatedStamp)
					{
						oldest = candidate.Value;
					}
				}
				if (oldest == null)
				{
					break;
				}
				RejectPlanLocked(oldest, "evicted (overflow 32)");
			}
			return plan;
		}
	}

	public static Plan Get(int planId, int peerKey)
	{
		lock (Gate)
		{
			if (planId == 0 || !World.Current.Plans.TryGetValue(planId, out var plan))
			{
				return null;
			}
			if (Now - plan.CreatedStamp > PlanLifetimeStopwatchTicks)
			{
				RejectPlanLocked(plan, "expired");
				return null;
			}
			// точное совпадение: peerKey==0 (хост) открывает только хостовые планы,
			// раньше 0 был безусловным wildcard'ом, отключавшим проверку владения
			if (plan.PeerKey != peerKey)
			{
				return null;
			}
			return plan;
		}
	}

	private static string OutcomeKey(int peerKey, string joinNonce, int requestId)
	{
		// VT205-06: ключ включает пира-владельца. Один nonce (публичный, а после
		// дисконнекта — переиспользуемый) больше не открывает исход чужого request'а.
		return $"{peerKey}:{joinNonce}:{requestId}";
	}

	// удаление плана БЕЗ решения клиента (истечение жизни, вытеснение переполнением)
	// с записью исхода Rejected и по PlanId, и по (nonce, requestId): план, ещё лежащий
	// в Plans, детерминированно не подтверждён — применение/отказ проходят через
	// Complete, удаляющий план. Без записи статуст-поллинг клиента (TryGetOutcomeByRequest)
	// и повторное подтверждение (TryGetOutcome) вечно получали OutcomeUnknown вместо
	// чистого отказа (клиент — rollback оптимистичной постройки и полную сверку мира)
	private static void RejectPlanLocked(Plan plan, string reason)
	{
		World.Current.Plans.Remove(plan.PlanId);
		World.Current.Outcomes[plan.PlanId] = ApplyResult.Rejected;
		World.Current.OutcomeStamps[plan.PlanId] = Now;
		if (plan.RequestId != 0)
		{
			StoreOutcomeByRequest(OutcomeKey(plan.PeerKey, plan.JoinNonce, plan.RequestId), ApplyResult.Rejected);
		}
		MpLog.Info($"REMOVAL-PLAN {reason} #{plan.PlanId} - исход Rejected записан");
	}

	public static void Complete(int planId, ApplyResult outcome, int requestId = 0, string joinNonce = null, int peerKey = 0)
	{
		lock (Gate)
		{
			if (planId != 0)
			{
				// API-уровень владения: чужой nonce не может завершить чужой план
				if (World.Current.Plans.TryGetValue(planId, out var plan))
				{
					if (!string.IsNullOrEmpty(plan.JoinNonce)
						&& !string.Equals(plan.JoinNonce, joinNonce, StringComparison.Ordinal))
					{
						MpLog.Info($"REMOVAL-STORE: Complete denied for plan {planId} — foreign nonce");
						return;
					}
					// исход наследует владельца плана; peerKey из вызова — лишь подсказка
					peerKey = plan.PeerKey;
				}
				World.Current.Outcomes[planId] = outcome;
				World.Current.OutcomeStamps[planId] = Now;
				World.Current.Plans.Remove(planId);
			}
			if (requestId != 0)
			{
				StoreOutcomeByRequest(OutcomeKey(peerKey, joinNonce, requestId), outcome);
			}
		}
	}

	public static bool TryGetOutcome(int planId, out ApplyResult outcome)
	{
		lock (Gate)
		{
			if (planId != 0 && World.Current.Outcomes.TryGetValue(planId, out outcome))
			{
				return true;
			}
			outcome = ApplyResult.Failed;
			return false;
		}
	}

	public static bool TryGetOutcomeByRequest(int peerKey, string joinNonce, int requestId, out ApplyResult outcome)
	{
		lock (Gate)
		{
			if (requestId != 0 && World.Current.OutcomesByRequest.TryGetValue(OutcomeKey(peerKey, joinNonce, requestId), out outcome))
			{
				return true;
			}
			outcome = ApplyResult.Failed;
			return false;
		}
	}

	public static Plan FindByRequest(string joinNonce, int requestId, int planId = 0)
	{
		lock (Gate)
		{
			if (requestId == 0)
			{
				return null;
			}
			long now = Now;
			long planLifetimeStopwatchTicks = PlanLifetimeStopwatchTicks;
			foreach (var plan in World.Current.Plans)
			{
				if (plan.Value.RequestId != requestId
					|| !string.Equals(plan.Value.JoinNonce, joinNonce, StringComparison.Ordinal)
					|| planId != 0 && plan.Value.PlanId != planId)
				{
					continue;
				}
				// те же проверки свежести, что у Get(): протухший план
				// больше не выдаётся (раньше FindByRequest игнорировал TTL)
				if (now - plan.Value.CreatedStamp > planLifetimeStopwatchTicks)
				{
					RejectPlanLocked(plan.Value, "expired");
					return null;
				}
				return plan.Value;
			}
			return null;
		}
	}

	public static void RemoveForPeer(int peerKey)
	{
		if (peerKey == 0)
		{
			return;
		}
		lock (Gate)
		{
			List<int> planIds = null;
			foreach (var plan in World.Current.Plans)
			{
				if (plan.Value.PeerKey == peerKey)
				{
					(planIds ??= new List<int>()).Add(plan.Key);
				}
			}
			if (planIds != null)
			{
				for (int i = 0; i < planIds.Count; i++)
				{
					World.Current.Plans.Remove(planIds[i]);
				}
			}
		}
	}

	public static void Clear()
	{
		lock (Gate)
		{
			World.Reset();
		}
	}

	private static void CleanupExpiredLocked()
	{
		if (World.Current.Plans.Count == 0 && World.Current.Outcomes.Count == 0)
		{
			return;
		}
		long now = Now;
		long planLifetimeStopwatchTicks = PlanLifetimeStopwatchTicks;
		List<Plan> expiredPlans = null;
		foreach (var plan in World.Current.Plans)
		{
			if (now - plan.Value.CreatedStamp > planLifetimeStopwatchTicks)
			{
				(expiredPlans ??= new List<Plan>()).Add(plan.Value);
			}
		}
		if (expiredPlans != null)
		{
			for (int i = 0; i < expiredPlans.Count; i++)
			{
				RejectPlanLocked(expiredPlans[i], "expired");
			}
		}
		List<int> expiredOutcomes = null;
		foreach (var outcomeStamp in World.Current.OutcomeStamps)
		{
			// исходы живут по-прежнему от окна клиента (4×Ttl), а не от продлённой
			// жизни плана: их горизонт — поллинг клиента, а не подтверждение
			if (now - outcomeStamp.Value > TtlStopwatchTicks * 4)
			{
				(expiredOutcomes ??= new List<int>()).Add(outcomeStamp.Key);
			}
		}
		if (expiredOutcomes != null)
		{
			for (int i = 0; i < expiredOutcomes.Count; i++)
			{
				World.Current.Outcomes.Remove(expiredOutcomes[i]);
				World.Current.OutcomeStamps.Remove(expiredOutcomes[i]);
			}
		}
	}
}
