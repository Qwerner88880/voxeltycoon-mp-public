using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Аудит стыков после применения пути: у каждого построенного куска смотрим концы без
// соединения и «почти-стыки» — свободный конец, рядом с которым (в пределах 0.15) лежит
// свободный конец другого куска. Именно такой стык игра обязана была соединить; в логе он
// виден с координатами и описанием обоих кусков, чтобы разбирать поломку по фактам.
public static partial class TrackSync
{
	private const float NearMissDistance = 0.15f;

	private const int MaxAuditLines = 8;

	// Счётчики аудита за сессию (сброс — TrackSync.ResetSessionState): одиночный
	// near-miss — рядовая диагностика одной постройки, а вот серия аномалий
	// подряд — похоже на систематику (гость регулярно недополучает сегменты),
	// её эскалация видна в логе без чтения сотен строк аудита
	private static int _auditTotalPieces;

	private static int _auditAnomalyStreak;

	internal static void AuditJoints(NetMessage msg, string side)
	{
		try
		{
			if (msg?.TrackSegments == null || msg.TrackSegments.Length == 0)
			{
				return;
			}
			int pieces = 0;
			int missing = 0;
			int freeEnds = 0;
			int nearMisses = 0;
			var lines = new List<string>();
			var world = Manager<WorldManager>.Current;
			// один батч-резолв вместо FindByRef на каждый сегмент: одиночный зовёт
			// BuildingManager.GetAll() — полную копию списка зданий мира, на большой
			// стройке сотни копий одним кадром (GC-спайк в момент постройки)
			var found = BuildCapture.FindByRefs(RefsOfSegments(msg.TrackSegments));
			for (int s = 0; s < msg.TrackSegments.Length; s++)
			{
				var segment = msg.TrackSegments[s];
				if (segment == null)
				{
					continue;
				}
				var track = found[s] as Track;
				if (track == null)
				{
					missing++;
					continue;
				}
				pieces++;
				for (int i = 0; i < track.ConnectionCount; i++)
				{
					var connection = track.GetConnection(i);
					if (connection == null || connection.IsConnected)
					{
						continue;
					}
					freeEnds++;
					Vector3 point = connection.Position;
					var other = FindFreeEndNear(world, track, point, out var otherTrack, out int otherIndex);
					if (other)
					{
						nearMisses++;
						if (lines.Count < MaxAuditLines)
						{
							lines.Add($"{Describe(track)} c{i} <-> {Describe(otherTrack)} c{otherIndex} at ({point.x:0.0},{point.y:0.0},{point.z:0.0})");
						}
					}
				}
			}
			_auditTotalPieces += pieces;
			if (missing > 0 || nearMisses > 0)
			{
				MpLog.Info($"TRACK-AUDIT[{side}]: pieces={pieces} missing={missing} freeEnds={freeEnds} nearMisses={nearMisses}"
					+ (lines.Count > 0 ? " :: " + string.Join(" | ", lines) : ""));
				_auditAnomalyStreak++;
				if (_auditAnomalyStreak >= 5)
				{
					MpLog.Error($"TRACK-AUDIT-ESCALATION[{side}]: 5 аудитов подряд с missing/nearMisses — похоже на систематику; кусков просмотрено за сессию: {_auditTotalPieces}");
					_auditAnomalyStreak = 0;
				}
			}
			else
			{
				_auditAnomalyStreak = 0;
				MpLog.Dbg($"TRACK-AUDIT[{side}]: pieces={pieces} freeEnds={freeEnds} ok");
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TrackSync.AuditJoints", swallowed);
		}
	}

	/// <summary>Клиент: после применения подтверждения хоста проверяем «то, что велено построить,
	/// действительно стоит». Не стоит — одна попытка достроить на месте, и если куска всё
	/// ещё нет, просим у хоста состояние этих зданий. Без ожидания 30-секундного хеша мира.</summary>
	internal static void VerifyApplied(NetMessage msg, Company company)
	{
		try
		{
			if (IsLiveHost || msg?.TrackSegments == null || msg.TrackSegments.Length == 0)
			{
				return;
			}
			var missing = new List<TrackSegmentDto>();
			// батч-резолв вместо FindByRef на каждый сегмент (полная копия списка
			// зданий мира на вызов): индексы found параллельны TrackSegments
			var found = BuildCapture.FindByRefs(RefsOfSegments(msg.TrackSegments));
			for (int s = 0; s < msg.TrackSegments.Length; s++)
			{
				var segment = msg.TrackSegments[s];
				if (segment == null)
				{
					continue;
				}
				var standing = found[s];
				if (standing == null || !SegmentMatches(standing, segment))
				{
					missing.Add(segment);
				}
			}
			if (missing.Count == 0)
			{
				return;
			}
			BuildSegments(missing.ToArray(), msg.TrackKind, company, charge: false);
			// повторная сверка — отдельным батчем ПОСЛЕ BuildSegments: мир изменился
			var repaired = BuildCapture.FindByRefs(RefsOfSegments(missing));
			int stillMissing = 0;
			for (int s = 0; s < missing.Count; s++)
			{
				var standing = repaired[s];
				if (standing != null && SegmentMatches(standing, missing[s]))
				{
					continue;
				}
				stillMissing++;
				if (stillMissing <= 5)
				{
					ModEntry.RequestBuildingResync(RefOfSegment(missing[s]), "track verify");
				}
			}
			MpLog.Info($"TRACK-VERIFY: {missing.Count} of {msg.TrackSegments.Length} segment(s) were absent/wrong after apply, "
				+ $"repaired {missing.Count - stillMissing}, still missing {stillMissing}");
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TrackSync.VerifyApplied", swallowed);
		}
	}

	// Ref-ключи сегментов той же длины и порядка (null-элемент — дыра на месте,
	// FindByRefs её пропускает и оставляет null в результате): для батч-резолва
	// одним вызовом вместо FindByRef на каждый сегмент
	private static BuildingRefDto[] RefsOfSegments(IList<TrackSegmentDto> segments)
	{
		var refs = new BuildingRefDto[segments.Count];
		for (int i = 0; i < segments.Count; i++)
		{
			if (segments[i] == null)
			{
				continue;
			}
			refs[i] = RefOfSegment(segments[i]);
		}
		return refs;
	}

	private static string Describe(Track track)
	{
		var sb = new StringBuilder();
		sb.Append(track.GetType().Name).Append('#').Append(track.AssetId).Append('@')
			.Append(track.Position.X).Append(',').Append(track.Position.Y).Append(',').Append(track.Position.Z)
			.Append(" r").Append((int)track.Rotation);
		var road = track as VoxelTycoon.Tracks.Roads.Road;
		if (road != null)
		{
			sb.Append(" t").Append((int)road.Type);
		}
		return sb.ToString();
	}

	private static bool FindFreeEndNear(WorldManager world, Track self, Vector3 point, out Track otherTrack, out int otherIndex)
	{
		otherTrack = null;
		otherIndex = -1;
		int cx = Mathf.FloorToInt(point.x);
		int cy = Mathf.RoundToInt(point.y);
		int cz = Mathf.FloorToInt(point.z);
		for (int dx = -1; dx <= 1; dx++)
		{
			for (int dz = -1; dz <= 1; dz++)
			{
				for (int dy = -1; dy <= 1; dy++)
				{
					object atCell = world.GetBuildings(new Xyz(cx + dx, cy + dy, cz + dz));
					if (atCell == null)
					{
						continue;
					}
					if (atCell is Building single)
					{
						if (CheckCandidate(single, self, point, out otherTrack, out otherIndex))
						{
							return true;
						}
					}
					else if (atCell is List<Building> list)
					{
						for (int i = 0; i < list.Count; i++)
						{
							if (CheckCandidate(list[i], self, point, out otherTrack, out otherIndex))
							{
								return true;
							}
						}
					}
				}
			}
		}
		return false;
	}

	private static bool CheckCandidate(Building candidate, Track self, Vector3 point, out Track otherTrack, out int otherIndex)
	{
		otherTrack = null;
		otherIndex = -1;
		var track = candidate as Track;
		if (track == null || track == self || !track.IsBuilt || track.GetType() != self.GetType())
		{
			return false;
		}
		for (int i = 0; i < track.ConnectionCount; i++)
		{
			var connection = track.GetConnection(i);
			if (connection == null || connection.IsConnected)
			{
				continue;
			}
			if (Vector3.Distance(connection.Position, point) <= NearMissDistance)
			{
				otherTrack = track;
				otherIndex = i;
				return true;
			}
		}
		return false;
	}
}
