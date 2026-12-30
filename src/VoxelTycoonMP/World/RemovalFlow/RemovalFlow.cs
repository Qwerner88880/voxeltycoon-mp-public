using System;
using System.Collections.Generic;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Снос с подтверждением: общие типы, состояние запросов и сравнение «план не устарел».
public static partial class RemovalFlow
{
	public class ReportView
	{
		public bool IsForbidden;

		public bool OutcomeUnknown;

		public List<string> ForbiddenReasons = new();

		public bool IsComplete = true;

		public List<string> IncompleteReasons = new();

		public int KnownAffectedRoutes;

		public List<string> AffectedRouteNames = new();

		// номера чужих объектов в запросе гостя: хост их пропустил, остальное снёс (или спросил)
		public List<int> SkippedTargets = new();
	}

	private enum PendingOpState
	{
		AwaitingAnalysis,
		AwaitingDecision,
		AwaitingOutcome,
		UnknownOutcome,
		// хост отказал «слишком часто» — тот же запрос уйдёт снова через RetryInterval
		WaitingRetry
	}

	private class PendingOp
	{
		public byte Kind;

		public string PayloadJson;

		public int PlanId;

		public PendingOpState State;

		public long Stamp;

		public int Polls;

		public int Retries;
	}

	private static bool _dialogOpen;

	private static readonly Dictionary<int, PendingOp> PendingOps = new();

	public static bool HasPendingOp
	{
		get
		{
			lock (PendingOps)
			{
				return PendingOps.Count > 0;
			}
		}
	}

	private static byte KindOf(NetMessage payload)
	{
		return payload.Type == MsgType.TrackBuildConfirmed ? RemovalPlanStore.KindTrackRebuild : RemovalPlanStore.KindDemolish;
	}

	private static bool SameRefs(BuildingRefDto[] a, BuildingRefDto[] b)
	{
		if (a.Length != b.Length)
		{
			return false;
		}
		// мультисет: дубли в наборе должны совпадать количеством, а не только наличием;
		// null — равноправный элемент набора с обеих сторон (отдельным счётчиком:
		// Dictionary<string,int> на net48 бросает на null-ключе)
		var counts = new Dictionary<string, int>();
		int leftNulls = 0;
		for (int i = 0; i < a.Length; i++)
		{
			if (a[i] == null)
			{
				leftNulls++;
				continue;
			}
			string leftKey = $"{a[i].AssetId}@{a[i].X},{a[i].Y},{a[i].Z},{a[i].Rotation}";
			counts[leftKey] = counts.TryGetValue(leftKey, out var leftCount) ? (leftCount + 1) : 1;
		}
		for (int i = 0; i < b.Length; i++)
		{
			if (b[i] == null)
			{
				if (leftNulls == 0)
				{
					return false;
				}
				leftNulls--;
				continue;
			}
			string rightKey = $"{b[i].AssetId}@{b[i].X},{b[i].Y},{b[i].Z},{b[i].Rotation}";
			if (!counts.TryGetValue(rightKey, out var rightCount) || rightCount <= 0)
			{
				return false;
			}
			counts[rightKey] = rightCount - 1;
		}
		return true;
	}

	private static bool SameIds(List<int> a, List<int> b)
	{
		if (a.Count != b.Count)
		{
			return false;
		}
		// мультимножество, как в SameRefs: set-сравнение считало [route,route]
		// равным [route,other] — изменение набора затронутых маршрутов не
		// детектировалось и confirm проходил по устаревшему отчёту
		var counts = new Dictionary<int, int>();
		for (int i = 0; i < a.Count; i++)
		{
			counts[a[i]] = counts.TryGetValue(a[i], out var leftCount) ? (leftCount + 1) : 1;
		}
		for (int i = 0; i < b.Count; i++)
		{
			if (!counts.TryGetValue(b[i], out var rightCount) || rightCount <= 0)
			{
				return false;
			}
			counts[b[i]] = rightCount - 1;
		}
		return true;
	}

	private static bool SameStrings(List<string> a, List<string> b)
	{
		if (a.Count != b.Count)
		{
			return false;
		}
		var counts = new Dictionary<string, int>();
		for (int i = 0; i < a.Count; i++)
		{
			counts[a[i]] = counts.TryGetValue(a[i], out var leftCount) ? (leftCount + 1) : 1;
		}
		for (int i = 0; i < b.Count; i++)
		{
			if (!counts.TryGetValue(b[i], out var rightCount) || rightCount <= 0)
			{
				return false;
			}
			counts[b[i]] = rightCount - 1;
		}
		return true;
	}

	private static NetMessage DeserializePayload(string payloadJson)
	{
		try
		{
			if (string.IsNullOrEmpty(payloadJson))
			{
				return null;
			}
			var payload = MpJson.Deserialize<NetMessage>(payloadJson);
			// Type внутреннего payload целиком от клиента. Любой, кроме двух легитимных,
			// не собирал цели (CollectTargetsFromPayload знает только точные типы), но
			// шёл в auto-apply — DemolitionSync.Apply читает msg.Obstacles без оглядки на
			// Type, снос выполнялся без анализа последствий, а бродкаст с исходным Type
			// клиенты отбрасывали как misdirected: объекты исчезали только у хоста
			if (payload != null
				&& payload.Type != MsgType.DemolishConfirmed
				&& payload.Type != MsgType.TrackBuildConfirmed)
			{
				return null;
			}
			return payload;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("RemovalFlow.DeserializePayload: MpJson.Deserialize", swallowed);
			return null;
		}
	}

	private static bool VersionsChanged(RemovalPlanStore.Plan plan)
	{
		foreach (var pair in plan.VersionSnapshot)
		{
			if (ObjectVersions.Get(pair.Key) != pair.Value)
			{
				MpLog.Info($"REMOVAL-VERSIONS-CHANGED: zone {pair.Key} {pair.Value} -> {ObjectVersions.Get(pair.Key)}");
				return true;
			}
		}
		return false;
	}

	private static BuildingRefDto[] RefsOf(List<Building> targets)
	{
		var refs = new BuildingRefDto[targets.Count];
		for (int i = 0; i < targets.Count; i++)
		{
			refs[i] = BuildCapture.RefOf(targets[i]);
		}
		return refs;
	}

	public static string SerializeReport(OperationImpact.RemovalReport report)
	{
		return MpJson.Serialize(new ReportView
		{
			IsForbidden = report.IsForbidden,
			ForbiddenReasons = new List<string>(report.ForbiddenReasons),
			IsComplete = report.IsComplete,
			IncompleteReasons = new List<string>(report.IncompleteReasons),
			KnownAffectedRoutes = report.KnownAffectedRoutes,
			AffectedRouteNames = new List<string>(report.AffectedRouteNames),
			SkippedTargets = new List<int>(report.SkippedTargets)
		});
	}

	// Номера чужих целей. Своего в запросе нет совсем — пусто: пропускать нечего, это обычный отказ
	internal static List<int> ForeignTargets<T>(T[] found, Func<T, bool> canModify) where T : class
	{
		var foreign = new List<int>();
		bool anyOwn = false;
		for (int i = 0; i < found.Length; i++)
		{
			if (found[i] == null)
			{
				continue;
			}
			if (canModify(found[i]))
			{
				anyOwn = true;
			}
			else
			{
				foreign.Add(i);
			}
		}
		if (!anyOwn)
		{
			foreign.Clear();
		}
		return foreign;
	}

	internal static void DropTargets(NetMessage payload, List<int> skipped)
	{
		if (skipped.Count == 0 || payload?.Obstacles == null)
		{
			return;
		}
		var drop = new HashSet<int>(skipped);
		var kept = new List<BuildingRefDto>(payload.Obstacles.Length);
		for (int i = 0; i < payload.Obstacles.Length; i++)
		{
			if (!drop.Contains(i))
			{
				kept.Add(payload.Obstacles[i]);
			}
		}
		payload.Obstacles = kept.ToArray();
	}

	// reason == null — «пустой» отчёт для RemovalPlan без отчёта (auto-applied,
	// SendPlan); иначе — отчёт запрета с причиной (SendRejectedPlan)
	private static string SerializeRejected(string reason)
	{
		var report = new ReportView();
		if (reason != null)
		{
			report.IsForbidden = true;
			report.ForbiddenReasons.Add(reason);
		}
		return MpJson.Serialize(report);
	}

	public static ReportView ParseReport(string json)
	{
		try
		{
			return string.IsNullOrEmpty(json) ? new ReportView() : MpJson.Deserialize<ReportView>(json);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("RemovalFlow.ParseReport: MpJson.Deserialize", swallowed);
			return new ReportView
			{
				IsForbidden = true,
				ForbiddenReasons = { "apply_error: bad report json" }
			};
		}
	}
}
