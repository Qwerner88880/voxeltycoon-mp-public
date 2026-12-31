using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Сверка светофоров, проводов, владельцев и маршрутов, сторона хоста. Виды идут по очереди, раз в
/// секунду один: обход всего сразу был бы заметен в кадре. Гость, у которого отпечаток другой, спрашивает
/// отпечатки участков, а потом содержимое разошедшихся.</summary>
internal static class LinkCheckHost
{
	/// <summary>ZoneMode сообщения-отпечатка: номера 0 и 1 — ответы на запросы гостя, как у сверки построек.</summary>
	internal const int DigestMode = 2;

	private const float DigestIntervalSeconds = 1f;

	private const float SummaryIntervalSeconds = 300f;

	// гость спрашивает не чаще, чем приходят отпечатки; запас — на пачку, задержавшуюся в сети
	private const int RequestBurst = 4;

	private sealed class State
	{
		public readonly LinkKind[] Kinds = LinkKind.All();

		public readonly LinkKind[] Order;

		public int Next;

		public float LastDigestAt;

		public float LastSummaryAt;

		public double WorstMs;

		public string WorstKind;

		public State()
		{
			Order = LinkKind.CheckOrder(Kinds);
		}
	}

	private static readonly WorldSessionData<State> World = new();

	internal static void Reset()
	{
		World.Reset();
	}

	internal static void Tick()
	{
		var net = ModEntry.Net;
		float now = Time.unscaledTime;
		var state = World.Current;
		if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience() || now - state.LastDigestAt < DigestIntervalSeconds)
		{
			return;
		}
		state.LastDigestAt = now;
		var kind = state.Order[state.Next];
		state.Next = (state.Next + 1) % state.Order.Length;
		try
		{
			var watch = Stopwatch.StartNew();
			var digest = new LinkDigest();
			if (!kind.Scan(digest))
			{
				return;
			}
			NoteCost(state, kind, watch.Elapsed.TotalMilliseconds, now);
			net.BroadcastLow(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.BuildingZones,
				ZoneMode = DigestMode,
				StateHealGroups = kind.Name,
				ZoneRoot = digest.Root,
				ChunkCount = digest.Count
			}));
		}
		catch (Exception ex)
		{
			MpLog.Swallowed($"LinkCheckHost.Tick: {kind.Name}", ex);
		}
	}

	private static void NoteCost(State state, LinkKind kind, double ms, float now)
	{
		if (ms > state.WorstMs)
		{
			state.WorstMs = ms;
			state.WorstKind = kind.Name;
		}
		if (now - state.LastSummaryAt >= SummaryIntervalSeconds)
		{
			state.LastSummaryAt = now;
			MpLog.Info($"LINK-CHECK summary(host): slowest pass {state.WorstMs:0.0} ms ({state.WorstKind})");
			state.WorstMs = 0;
		}
	}

	/// <summary>MsgType.BuildingZonesRequest с названным видом.</summary>
	internal static void Answer(NetMessage msg, int peerKey)
	{
		try
		{
			var kind = LinkKind.Find(World.Current.Kinds, msg.StateHealGroups);
			if (!ModEntry.Net.IsHost || kind == null)
			{
				return;
			}
			if (msg.ZoneMode == 0)
			{
				if (HostRequestThrottle.AllowBurst(peerKey, HostRequestThrottle.LinkVector, 1f, RequestBurst))
				{
					SendParts(kind, peerKey);
				}
				return;
			}
			if (msg.ZoneKeys == null || msg.ZoneKeys.Length == 0 || msg.ZoneKeys.Length > WorldSyncHost.MaxZonesPerRequest
				|| !HostRequestThrottle.AllowBurst(peerKey, HostRequestThrottle.LinkItems, 1f, RequestBurst))
			{
				return;
			}
			if (kind.ByVehicle)
			{
				RouteSync.SendSchedulesTo(peerKey, msg.ZoneKeys);
				return;
			}
			var parts = new HashSet<int>(msg.ZoneKeys);
			WorldSyncHost.StreamZoneItems(peerKey, kind.Name, parts, new List<string>(kind.ItemsIn(parts)), OperationStreams.WorldSeq);
		}
		catch (Exception ex)
		{
			MpLog.Error($"LinkCheckHost.Answer failed: {ex.Message}");
		}
	}

	private static void SendParts(LinkKind kind, int peerKey)
	{
		var digest = new LinkDigest();
		if (!kind.Scan(digest))
		{
			return;
		}
		var keys = new int[digest.Parts.Count];
		var sums = new long[keys.Length];
		var counts = new int[keys.Length];
		int at = 0;
		foreach (var part in digest.Parts)
		{
			keys[at] = part.Key;
			sums[at] = unchecked((long)part.Value.Sum);
			counts[at++] = part.Value.Count;
		}
		NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
		{
			Type = MsgType.BuildingZones,
			ZoneMode = 0,
			StateHealGroups = kind.Name,
			ZoneKeys = keys,
			ZoneSums = sums,
			ZoneCounts = counts
		}));
	}
}
