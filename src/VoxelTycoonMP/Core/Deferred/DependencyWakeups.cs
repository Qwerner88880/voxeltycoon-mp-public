using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Пробуждение ждущих зависимостей: применённые постройки и пути, снесённые владельцы.
internal sealed class DependencyWakeups
{
	private readonly DependencyWaits _dependencyWaits;

	private readonly ConveyorSync _conveyorSync;

	internal DependencyWakeups(DependencyWaits dependencyWaits, ConveyorSync conveyorSync)
	{
		_dependencyWaits = dependencyWaits;
		_conveyorSync = conveyorSync;
	}

	internal void NotifyBuildingApplied(Building b)
	{
		if (b == null || !MpSettings.Data.DependencyWakeups)
		{
			return;
		}
		try
		{
			var registry = _dependencyWaits.Registry;
			if (registry == null)
			{
				return;
			}
			int id = b.Id;
			registry.NotifyKeyReady(DependencyKeys.Of(b.AssetId, b.Position.X, b.Position.Y, b.Position.Z), id);
			if (b is not Track)
			{
				return;
			}
			// Список клеток берётся один раз и служит обеим фазам: NotifyKeyReady и
			// (если wake по главному ключу не сработал) WakeParkedByKey по клеткам.
			var trackPositions = b.TakeXzPositions();
			try
			{
				for (int i = 0; i < trackPositions.Count; i++)
				{
					registry.NotifyKeyReady(DependencyKeys.Of(b.AssetId, trackPositions[i].X, b.Position.Y, trackPositions[i].Z),
						id);
				}
				string trackKey = DependencyKeys.Of(b.AssetId, b.Position.X, b.Position.Y, b.Position.Z);
				int woken = _conveyorSync.WakeParkedByKey(trackKey);
				for (int i = 0; woken == 0 && i < trackPositions.Count; i++)
				{
					woken = _conveyorSync.WakeParkedByKey(DependencyKeys.Of(b.AssetId,
						trackPositions[i].X, b.Position.Y, trackPositions[i].Z));
				}
			}
			finally
			{
				((IDisposable)trackPositions)?.Dispose();
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"NotifyBuildingApplied failed: {ex.Message}");
		}
	}

	internal void NotifyTrackSegmentsApplied(NetMessage msg)
	{
		if (msg?.TrackSegments == null || !MpSettings.Data.DependencyWakeups)
		{
			return;
		}
		try
		{
			foreach (var segment in msg.TrackSegments)
			{
				if (segment != null)
				{
					var building = BuildCapture.FindByRef(new BuildingRefDto
					{
						AssetId = segment.AssetId,
						X = segment.X,
						Y = segment.Y,
						Z = segment.Z,
						Rotation = segment.Rotation
					});
					if (building != null && building.IsBuilt)
					{
						NotifyBuildingApplied(building);
					}
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"NotifyTrackSegmentsApplied failed: {ex.Message}");
		}
	}

	internal static List<(string key, int id)> CollectObstacleOwners(BuildingRefDto[] obstacles)
	{
		var owners = new List<(string, int)>();
		if (obstacles == null)
		{
			return owners;
		}
		try
		{
			// одним батчем: одиночный поиск на препятствие — это полный проход по миру
			// на каждое, и крупный список из сети стоил бы хосту «здания × препятствия»
			var found = BuildCapture.FindByRefs(obstacles);
			for (int obstacleIndex = 0; obstacleIndex < found.Length; obstacleIndex++)
			{
				var building = found[obstacleIndex];
				if (building == null)
				{
					continue;
				}
				owners.Add((DependencyKeys.Of(building.AssetId, building.Position.X, building.Position.Y, building.Position.Z), building.Id));
				if (building is not Track)
				{
					continue;
				}
				var trackPositions = building.TakeXzPositions();
				try
				{
					for (int i = 0; i < trackPositions.Count; i++)
					{
						owners.Add((DependencyKeys.Of(building.AssetId, trackPositions[i].X, building.Position.Y,
							trackPositions[i].Z), building.Id));
					}
				}
				finally
				{
					((IDisposable)trackPositions)?.Dispose();
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ModEntry.CollectObstacleOwners failed: {ex.Message}");
		}
		return owners;
	}

	internal void NotifyOwnersRemoved(List<(string key, int id)> owners)
	{
		try
		{
			var net = SessionContext.Net;
			if (net != null && net.IsActive && net.IsHost && owners != null)
			{
				float now = Time.unscaledTime;
				var ownerKeys = new List<string>(owners.Count);
				foreach (var owner in owners)
				{
					ownerKeys.Add(owner.key);
				}
				HostDependencyAnswers.NoteRemoved(ownerKeys, OperationStreams.WorldSeq, now);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ModEntry.NotifyOwnersRemoved failed near _removalJournal.BindWorld: {ex.Message}");
		}
		if (owners == null || !MpSettings.Data.DependencyWakeups)
		{
			return;
		}
		try
		{
			var registry = _dependencyWaits.Registry;
			if (registry == null)
			{
				return;
			}
			foreach (var (key, ownerBuildingId) in owners)
			{
				registry.NotifyKeyGone(key, ownerBuildingId);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ModEntry.NotifyOwnersRemoved failed near dependencyRegistry.NotifyKeyGone: {ex.Message}");
		}
	}
}
