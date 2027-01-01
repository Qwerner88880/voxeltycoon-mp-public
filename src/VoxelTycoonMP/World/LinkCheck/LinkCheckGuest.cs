using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Сверка светофоров, проводов, владельцев и маршрутов, сторона гостя. Раньше они приходили только
/// при изменении: пропущенное сообщение оставляло гостя с чужой картиной до перезахода. Порядок: отпечаток
/// разошёлся дважды подряд → какие участки → что в них → второе подтверждение → починка на месте.</summary>
internal static class LinkCheckGuest
{
	private const float AskAgainSeconds = 2f;

	private const float IdleAskAgainSeconds = 60f;

	// за раз, чтобы починка большого расхождения не остановила кадр
	private const int MaxRepairsPerAnswer = 100;

	// участок, который столько раз спросили без толку, уступает очередь остальным
	private const int MaxPartTries = 4;

	private sealed class KindState
	{
		public LinkKind Kind;

		public int Misses;

		public float DifferSince;

		public float AskedAt = -999f;

		public int DifferingParts;

		public bool Stuck;

		// ответ хоста не дал ни починки, ни того, что ждёт второго подтверждения: частые вопросы ничего не изменят
		public bool Idle;

		// чем отпечаток хоста отличался от своего, когда чинить стало нечего
		public long IdleGap;

		public long AskedGap;

		public int NewGapSeen;

		public readonly Dictionary<int, int> PartTries = new();

		public readonly LinkConfirmations Confirmations = new();

		public HashSet<string> Incoming;

		public int ExpectedChunk;
	}

	private sealed class State
	{
		public readonly KindState[] Kinds = Array.ConvertAll(LinkKind.All(), kind => new KindState { Kind = kind });

		public int Checks;

		public int Mismatches;

		public int Requests;

		public int Repairs;
	}

	private static readonly WorldSessionData<State> World = new();

	internal static void Reset()
	{
		World.Reset();
	}

	internal static int Checks => World.Current.Checks;

	internal static int Mismatches => World.Current.Mismatches;

	internal static int Requests => World.Current.Requests;

	internal static int Repairs => World.Current.Repairs;

	/// <summary>Сколько видов расходится дольше одной проверки: разовое расхождение — новость в пути.</summary>
	internal static int DifferingKinds => World.Current.Kinds.Count(state => state.Misses > 1);

	/// <summary>Для отчёта игрока: что именно расходится. Пусто — всё совпало.</summary>
	internal static string Describe()
	{
		return string.Join(", ", World.Current.Kinds.Where(state => state.Misses > 1)
			.Select(state => state.Kind.Title + (state.Stuck ? " (не чинится)" : "")));
	}

	/// <summary>MsgType.BuildingZones с названным видом.</summary>
	internal static void OnMessage(NetMessage msg)
	{
		try
		{
			var net = ModEntry.Net;
			var state = Array.Find(World.Current.Kinds, candidate => candidate.Kind.Name == msg.StateHealGroups);
			if (net == null || !net.IsActive || net.IsHost || state == null || WorldRecovery.ClientApplyBroken)
			{
				return;
			}
			switch (msg.ZoneMode)
			{
				case LinkCheckHost.DigestMode:
					OnDigest(net, state, msg);
					break;
				case 0:
					OnParts(net, state, msg);
					break;
				case 1:
					OnItems(state, msg);
					break;
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"LinkCheckGuest.OnMessage failed ({msg.StateHealGroups}): {ex.Message}");
		}
	}

	private static void OnDigest(NetSession net, KindState state, NetMessage msg)
	{
		var digest = new LinkDigest();
		if (!state.Kind.Scan(digest))
		{
			return;
		}
		World.Current.Checks++;
		float now = Time.unscaledTime;
		if (digest.Matches(msg))
		{
			NoteEqual(state, digest.Count, now);
			return;
		}
		if (++state.Misses == 1)
		{
			state.DifferSince = now;
			return;
		}
		if (state.Misses == 2)
		{
			World.Current.Mismatches++;
		}
		long gap = unchecked(msg.ZoneRoot - digest.Root);
		state.NewGapSeen = gap == state.IdleGap ? 0 : state.NewGapSeen + 1;
		if (state.NewGapSeen > 1)
		{
			// к застрявшему прибавилось новое расхождение, и это не новость в пути: минуты оно ждать не должно
			state.Idle = false;
		}
		if (NewsUnderway() || now - state.AskedAt < (state.Idle ? IdleAskAgainSeconds : AskAgainSeconds))
		{
			return;
		}
		state.AskedAt = now;
		state.AskedGap = gap;
		Ask(net, state, null);
	}

	// Постройка ещё в пути или пропала: сначала её вернёт сверка построек, а светофору и проводу без неё негде стоять
	private static bool NewsUnderway()
	{
		return GuestConfirmations.PendingCount > 0 || PendingCommands.HasPendingBuildKeys()
			|| (WorldSyncStats.Current.Diverged && !WorldSyncStats.Current.Stuck);
	}

	private static void NoteEqual(KindState state, int count, float now)
	{
		if (state.Misses > 1)
		{
			MpLog.Info($"LINK-CHECK: {state.Kind.Name} in sync again after {now - state.DifferSince:0}s ({count})");
		}
		state.Misses = 0;
		state.DifferingParts = 0;
		state.Stuck = false;
		state.Idle = false;
		state.PartTries.Clear();
		state.Confirmations.Forget();
	}

	// parts == null — спросить отпечатки участков, иначе — содержимое названных
	private static void Ask(NetSession net, KindState state, List<int> parts)
	{
		World.Current.Requests++;
		net.SendToHost(MpJson.Serialize(new NetMessage
		{
			Type = MsgType.BuildingZonesRequest,
			ZoneMode = parts == null ? 0 : 1,
			StateHealGroups = state.Kind.Name,
			ZoneKeys = parts?.ToArray()
		}));
	}

	private static void OnParts(NetSession net, KindState state, NetMessage msg)
	{
		var digest = new LinkDigest();
		if (msg.ZoneKeys == null || msg.ZoneSums?.Length != msg.ZoneKeys.Length || msg.ZoneCounts?.Length != msg.ZoneKeys.Length
			|| !state.Kind.Scan(digest))
		{
			return;
		}
		var differing = digest.DifferingFrom(msg, state.Kind.ByVehicle);
		state.DifferingParts = differing.Count;
		if (state.Kind.ByVehicle)
		{
			differing = ConfirmedVehicles(state, differing);
			World.Current.Repairs += differing.Count;
		}
		else
		{
			differing = NextParts(state.PartTries, differing);
		}
		if (differing.Count > 0)
		{
			MpLog.Info($"LINK-CHECK: {state.Kind.Name} differs in {state.DifferingParts} place(s), asking about "
				+ string.Join(",", state.Kind.ByVehicle ? differing : differing.Take(4)));
			Ask(net, state, differing);
		}
	}

	// правку, которую гость ещё не отправил, ответ хоста стёр бы у него на глазах
	private static List<int> ConfirmedVehicles(KindState state, List<int> differing)
	{
		var ids = differing.Where(id => !RouteEditSync.IsBeingEdited(id)).Select(id => id.ToString()).ToList();
		var confirmed = state.Confirmations.Confirm(ids, Time.unscaledTime, WorldSyncHost.MaxZonesPerRequest, out int hopeless);
		NoteStuck(state, ids, confirmed, hopeless);
		NoteIdle(state, ids.Count > 0 && NothingToDo(ids.Count, confirmed.Count, hopeless));
		return confirmed.ConvertAll(int.Parse);
	}

	/// <summary>Начатые участки — первыми: починке нужны два ответа подряд об одном и том же месте. Безнадёжные идут
	/// последними и по кругу, парами вопросов: иначе первые шестнадцать навсегда заслонили бы остальных.</summary>
	internal static List<int> NextParts(Dictionary<int, int> tries, List<int> differing)
	{
		foreach (int settled in tries.Keys.Except(differing).ToList())
		{
			tries.Remove(settled);
		}
		int TriesOf(int part) => tries.TryGetValue(part, out int count) ? count : 0;
		var next = differing.OrderBy(part => TriesOf(part) >= MaxPartTries)
			.ThenByDescending(part => TriesOf(part) < MaxPartTries ? TriesOf(part) : TriesOf(part) % 2).ThenBy(TriesOf).ThenBy(part => part)
			.Take(WorldSyncHost.MaxZonesPerRequest).ToList();
		foreach (int part in next)
		{
			tries[part] = TriesOf(part) + 1;
		}
		return next;
	}

	private static void OnItems(KindState state, NetMessage msg)
	{
		if (msg.ZoneKeys == null || msg.BuildingRefs == null)
		{
			return;
		}
		if (msg.ChunkIndex == 0)
		{
			state.Incoming = new HashSet<string>();
			state.ExpectedChunk = 0;
		}
		if (state.Incoming == null || msg.ChunkIndex != state.ExpectedChunk)
		{
			return;
		}
		state.Incoming.UnionWith(msg.BuildingRefs);
		state.ExpectedChunk++;
		if (state.ExpectedChunk < msg.ChunkCount)
		{
			return;
		}
		var host = state.Incoming;
		state.Incoming = null;
		Repair(state, host, state.Kind.ItemsIn(new HashSet<int>(msg.ZoneKeys)));
	}

	private static void Repair(KindState state, HashSet<string> host, HashSet<string> local)
	{
		var missing = new List<string>();
		var extra = new List<string>();
		state.Kind.Compare(host, local, missing, extra);
		// один предмет не бывает и лишним, и недостающим: общий список не путает стороны
		var differing = new List<string>(extra);
		differing.AddRange(missing);
		var confirmed = new HashSet<string>(state.Confirmations.Confirm(differing, Time.unscaledTime, MaxRepairsPerAnswer, out int hopeless));
		NoteStuck(state, differing, confirmed, hopeless);
		NoteIdle(state, state.PartTries.Count >= state.DifferingParts && NothingToDo(differing.Count, confirmed.Count, hopeless));
		if (confirmed.Count == 0)
		{
			return;
		}
		missing.RemoveAll(item => !confirmed.Contains(item));
		extra.RemoveAll(item => !confirmed.Contains(item));
		World.Current.Repairs += confirmed.Count;
		MpLog.Info($"LINK-HEAL: {state.Kind.Name} +{missing.Count} -{extra.Count}: {string.Join(" ", confirmed.Take(3))}");
		state.Kind.Repair(missing, extra);
	}

	/// <summary>Чинить нечего и ждать нечего. Так бывает и без единого расхождения в списке: у хозяина постройки,
	/// которой у гостя нет, сверять не с чем — её возвращает сверка построек.</summary>
	internal static bool NothingToDo(int differing, int confirmed, int hopeless)
	{
		return confirmed == 0 && hopeless == differing;
	}

	private static void NoteIdle(KindState state, bool idle)
	{
		state.Idle = idle;
		state.IdleGap = state.AskedGap;
		state.NewGapSeen = 0;
	}

	private static void NoteStuck(KindState state, List<string> differing, ICollection<string> confirmed, int hopeless)
	{
		if (hopeless == 0 || confirmed.Count > 0 || state.Stuck)
		{
			return;
		}
		state.Stuck = true;
		MpLog.Error($"LINK-CHECK STUCK: {state.Kind.Name} still differs after {LinkConfirmations.MaxTries} repairs, will keep trying less often: "
			+ string.Join(" ", differing.Take(3)));
	}
}
