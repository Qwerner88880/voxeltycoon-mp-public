using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Лечение «ends»-расхождения: у клиента остались куски путей со свободными концами, а у
/// хоста дорога замкнута. Сверка зданий городские куски не видит (WorldZones их не считает), поэтому
/// осиротевший кусок снесённой хостом городской улицы или недостающий сосед живут вечно. Клиент
/// присылает хосту список своих кусков со свободным концом; хост по каждому говорит истину:
///  - у хоста такого куска нет — клиенту уходит снос;
///  - есть — клиенту уходят соседи этого куска (недостающий сосед достроится, стоящие пропускаются).</summary>
internal static class FreeEndHeal
{
	internal static readonly string Tag = "free-ends";

	private const int MaxRefs = 32;

	private static float _lastRequestAt = -999f;

	private static long _answerCounter;

	/// <summary>Клиент: «ends» расходится дольше положенного — спросить хоста о своих свободных концах.</summary>
	internal static void RequestIfDue(NetSession net)
	{
		try
		{
			float now = Time.unscaledTime;
			if (net == null || !net.IsActive || net.IsHost || now - _lastRequestAt < 60f)
			{
				return;
			}
			var pending = PendingCommands.PendingBuildKeys();
			var refs = new List<string>();
			var buildings = LazyManager<BuildingManager>.Current.GetAll();
			for (int i = 0; i < buildings.Count && refs.Count < MaxRefs; i++)
			{
				if (buildings[i] is not Track track || !track.IsBuilt || track.Parent != null)
				{
					continue;
				}
				bool free = false;
				for (int c = 0; c < track.ConnectionCount && !free; c++)
				{
					var connection = track.GetConnection(c);
					free = connection != null && !connection.IsConnected;
				}
				if (!free)
				{
					continue;
				}
				var pos = track.Position;
				string key = $"{track.AssetId}@{pos.X},{pos.Y},{pos.Z},{(int)track.Rotation}";
				// собственная постройка, которую хост ещё не подтвердил, — не сирота
				if (pending.Contains(key))
				{
					continue;
				}
				refs.Add(key);
			}
			if (refs.Count == 0)
			{
				return;
			}
			_lastRequestAt = now;
			MpLog.Info($"FREE-END-HEAL: asking host about {refs.Count} piece(s) with a free end");
			net.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.BuildingResyncRequest,
				Reason = Tag,
				BuildingRefs = refs.ToArray()
			}));
		}
		catch (Exception ex)
		{
			MpLog.Swallowed("FreeEndHeal.RequestIfDue", ex);
		}
	}

	/// <summary>Хост: ответить клиенту по списку кусков со свободным концом.</summary>
	internal static void Answer(NetMessage msg, int peerKey)
	{
		try
		{
			if (msg.BuildingRefs == null || peerKey == 0)
			{
				return;
			}
			// ответ обходит троттл адресного батча в WorldSyncHost.AnswerResync, а стоит до 32
			// FindByRef (каждый — полный проход по зданиям) на главном потоке хоста.
			// Легитимный клиент спрашивает не чаще раза в 60 с (RequestIfDue), чаще шлёт
			// только сломанный/злонамеренный пир. Kind — тот же, что у адресного батча
			// BuildingResync: один тип сообщения — один частотный бюджет на пира
			if (!HostRequestThrottle.Allow(peerKey, HostRequestThrottle.BuildingResyncBatch, 1f))
			{
				return;
			}
			var absent = new List<BuildingRefDto>();
			// клиент строит весь батч одним msg.TrackKind и одной компанией (TrackSync.Apply),
			// поэтому смешивать в одном сообщении соседей разных видов/владельцев нельзя —
			// куски чужого вида строились бы через неверный менеджер, чужие куски получали
			// бы CompanyId 0 → локальную компанию клиента
			var neighborGroups = new Dictionary<(TrackKind Kind, int CompanyId), List<TrackSegmentDto>>();
			var seen = new HashSet<Track>();
			int count = Math.Min(msg.BuildingRefs.Length, MaxRefs);
			for (int i = 0; i < count; i++)
			{
				var dto = ParseKey(msg.BuildingRefs[i]);
				if (dto == null)
				{
					continue;
				}
				var building = BuildCapture.FindByRef(dto);
				if (building == null)
				{
					absent.Add(dto);
					continue;
				}
				if (building is not Track track)
				{
					continue;
				}
				for (int c = 0; c < track.ConnectionCount; c++)
				{
					var connection = track.GetConnection(c);
					if (connection == null)
					{
						continue;
					}
					foreach (var outer in connection.OuterConnections)
					{
						var neighbor = outer?.Track;
						if (neighbor == null || !neighbor.IsBuilt || neighbor.Parent != null || !seen.Add(neighbor))
						{
							continue;
						}
						var segment = TrackSync.SegmentDtoOf(neighbor);
						if (segment != null)
						{
							var groupKey = (segment.TrackKindForRebuild, neighbor.Company != null ? (int)neighbor.Company.Id : 0);
							if (!neighborGroups.TryGetValue(groupKey, out var group))
							{
								group = new List<TrackSegmentDto>();
								neighborGroups[groupKey] = group;
							}
							group.Add(segment);
						}
					}
				}
			}
			if (absent.Count > 0)
			{
				NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
				{
					Type = MsgType.DemolishConfirmed,
					Obstacles = absent.ToArray(),
					OperationId = ((long)0x7FFE << 40) | Interlocked.Increment(ref _answerCounter)
				}));
			}
			if (neighborGroups.Count > 0)
			{
				foreach (var group in neighborGroups)
				{
					NetSession.SendToPeerKey(peerKey, MpJson.Serialize(new NetMessage
					{
						Type = MsgType.TrackBuildConfirmed,
						TrackKind = group.Key.Kind,
						TrackSegments = group.Value.ToArray(),
						CompanyId = (byte)group.Key.CompanyId
					}));
				}
			}
			int neighborCount = 0;
			foreach (var group in neighborGroups.Values)
			{
				neighborCount += group.Count;
			}
			MpLog.Info($"FREE-END-HEAL: peer {peerKey}: {count} asked, {absent.Count} absent at host (demolish sent), "
				+ $"{neighborCount} neighbour piece(s) sent in {neighborGroups.Count} message(s)");
		}
		catch (Exception ex)
		{
			MpLog.Error($"FreeEndHeal.Answer failed: {ex.Message}");
		}
	}

	private static BuildingRefDto ParseKey(string key)
	{
		try
		{
			string[] parts = key.Split('@');
			if (parts.Length != 2)
			{
				return null;
			}
			string[] c = parts[1].Split(',');
			if (c.Length != 4)
			{
				return null;
			}
			return new BuildingRefDto
			{
				AssetId = int.Parse(parts[0]),
				X = int.Parse(c[0]),
				Y = int.Parse(c[1]),
				Z = int.Parse(c[2]),
				Rotation = int.Parse(c[3])
			};
		}
		catch (Exception)
		{
			return null;
		}
	}
}
