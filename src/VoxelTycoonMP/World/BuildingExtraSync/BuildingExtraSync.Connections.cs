using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;
// Ссылки на соединения путей (выезды депо, остановки платформ): запись в сообщение и поиск в мире.
public static partial class BuildingExtraSync
{
	private static string Describe(TrackConnection connection, TrackRefDto sentRef)
	{
		if (connection == null)
		{
			return "null (no connection at all)";
		}
		if (connection.Track == null)
		{
			return "connection.Track is null";
		}
		Building track = connection.Track;
		return $"{track.GetType().Name}#{track.AssetId}@{track.Position.X},{track.Position.Y},{track.Position.Z} rot={(int)track.Rotation} "
			+ $"idx={connection.Index} -> sent as X={sentRef?.X},Y={sentRef?.Y},Z={sentRef?.Z} rot={sentRef?.Rotation}";
	}

	private static TrackRefDto RefOfConnection(TrackConnection connection)
	{
		if ((connection?.Track) == null)
		{
			return null;
		}
		var trackRef = BuildCapture.RefOf(connection.Track);
		return new TrackRefDto
		{
			AssetId = trackRef.AssetId,
			X = trackRef.X,
			Y = trackRef.Y,
			Z = trackRef.Z,
			Rotation = trackRef.Rotation,
			Shape = trackRef.Shape,
			ConnectionIndex = connection.Index
		};
	}

	private static TrackRefDto[] RefsOfConnections(TrackConnection[] connections)
	{
		if (connections == null || connections.Length == 0)
		{
			return null;
		}
		var refs = new TrackRefDto[connections.Length];
		int count = 0;
		for (int i = 0; i < connections.Length; i++)
		{
			var connectionRef = RefOfConnection(connections[i]);
			if (connectionRef != null)
			{
				refs[count++] = connectionRef;
			}
		}
		if (count == refs.Length)
		{
			return refs;
		}
		var trimmed = new TrackRefDto[count];
		Array.Copy(refs, trimmed, count);
		return trimmed;
	}

	private static TrackConnection ResolveConnection(TrackRefDto connectionRef, bool isPreview = false)
	{
		if (connectionRef == null)
		{
			return null;
		}
		var building = BuildCapture.FindByRef(new BuildingRefDto
		{
			AssetId = connectionRef.AssetId,
			X = connectionRef.X,
			Y = connectionRef.Y,
			Z = connectionRef.Z,
			Rotation = connectionRef.Rotation,
			Shape = connectionRef.Shape
		});
		var track = building as Track;
		if (track == null)
		{
			// isPreview: встроенные пути чужой стройки в мире зрителя не построены, неразрешённый
			// стоп — норма; тихий null без MpLog.Error + DescribeNearby (полный проход по зданиям)
			if (!isPreview)
			{
				MpLog.Error(
					$"ResolveConnection: track not found for AssetId={connectionRef.AssetId} Rotation={connectionRef.Rotation} at "
						+ $"{connectionRef.X},{connectionRef.Y},{connectionRef.Z} -- "
						+ $"{DescribeNearby(connectionRef.X, connectionRef.Y, connectionRef.Z)}");
			}
			return null;
		}
		// GetConnection — голый _connections[index] без проверки: сетевой индекс вне
		// диапазона валит исключением оставшуюся часть Apply (despawn-коннект депо,
		// платформы станции, привязка депозита пропускались молча)
		if (connectionRef.ConnectionIndex < 0 || connectionRef.ConnectionIndex >= track.ConnectionCount)
		{
			if (!isPreview)
			{
				MpLog.Error(
					$"ResolveConnection: connection index {connectionRef.ConnectionIndex} out of range (count={track.ConnectionCount}) for "
						+ $"AssetId={connectionRef.AssetId} at {connectionRef.X},{connectionRef.Y},{connectionRef.Z}");
			}
			return null;
		}
		return track.GetConnection(connectionRef.ConnectionIndex);
	}

	private static string DescribeNearby(int x, int y, int z)
	{
		try
		{
			var buildings = LazyManager<BuildingManager>.Current.GetAll();
			var nearby = new List<string>();
			int totalTracks = 0;
			for (int i = 0; i < buildings.Count; i++)
			{
				var candidate = buildings[i];
				if (candidate != null)
				{
					if (candidate is Track)
					{
						totalTracks++;
					}
					int dx = candidate.Position.X - x;
					int dz = candidate.Position.Z - z;
					if (dx * dx + dz * dz <= 225 && Math.Abs(candidate.Position.Y - y) <= 5)
					{
						var track = candidate as Track;
						nearby.Add(
							$"{candidate.GetType().Name}#{candidate.AssetId}@{candidate.Position.X},"
								+ $"{candidate.Position.Y},{candidate.Position.Z} "
								+ $"rot={(int)candidate.Rotation}{(track != null ? $" roadType={GetTrackTypeTag(track)}" : "")}");
					}
				}
			}
			return $"(total tracks in world: {totalTracks}) "
				+ $"{(nearby.Count == 0 ? "nothing within 15 tiles" : $"within 15 tiles: {string.Join(" | ", nearby)}")}";
		}
		catch (Exception ex)
		{
			return $"DescribeNearby failed: {ex.Message}";
		}
	}

	private static int GetTrackTypeTag(Track t)
	{
		try
		{
			var road = t as Road;
			if (road != null)
			{
				return (int)road.Type;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"BuildingExtraSync.GetTrackTypeTag failed: {ex.Message}");
		}
		return -1;
	}

	private static TrackConnection[] ResolveConnections(TrackRefDto[] connectionRefs)
	{
		if (connectionRefs == null || connectionRefs.Length == 0)
		{
			return Array.Empty<TrackConnection>();
		}
		// клиентский массив без капа замораживает хост: каждый элемент — линейный
		// скан всех зданий (FindByRef); соседние ветки капятся так же (16/64)
		if (connectionRefs.Length > 64)
		{
			MpLog.Error($"ResolveConnections: connections {connectionRefs.Length} > 64 — обрезано (подозрительная заявка)");
			Array.Resize(ref connectionRefs, 64);
		}
		var connections = new TrackConnection[connectionRefs.Length];
		for (int i = 0; i < connections.Length; i++)
		{
			connections[i] = ResolveConnection(connectionRefs[i]);
		}
		return connections;
	}
}
