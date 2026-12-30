using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Что из зависимостей сейчас стоит в мире: обходы построек по тем же ключам, что у DependencyKeys.
internal static class LiveBuildings
{
	internal static bool IsSatisfied(DependencyRegistry.DependencyRef dep)
	{
		try
		{
			if (dep?.Ref == null)
			{
				return false;
			}
			var building = BuildCapture.FindByRef(dep.Ref);
			if (building == null || !building.IsBuilt || building.IsDestroyed)
			{
				return false;
			}
			if (dep.Kind == DependencyRegistry.DepKind.TrackConnection)
			{
				var track = building as Track;
				if (track == null)
				{
					return false;
				}
				var connection = track.GetConnection(dep.ConnectionIndex);
				return connection != null && TrackSync.IsSaneConnection(connection);
			}
			return true;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModEntry.IsDependencySatisfied", swallowed);
			return false;
		}
	}

	internal static List<(string key, int id)> Owners()
	{
		var owners = new List<(string, int)>();
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < buildings.Count; i++)
		{
			var building = buildings[i];
			if (building == null || !building.IsBuilt || building.IsDestroyed)
			{
				continue;
			}
			try
			{
				int id = building.Id;
				owners.Add((DependencyKeys.Of(building.AssetId, building.Position.X, building.Position.Y, building.Position.Z), id));
				if (building is not Track)
				{
					continue;
				}
				var trackPositions = building.TakeXzPositions();
				try
				{
					for (int j = 0; j < trackPositions.Count; j++)
					{
						owners.Add((DependencyKeys.Of(building.AssetId, trackPositions[j].X, building.Position.Y, trackPositions[j].Z), id));
					}
				}
				finally
				{
					((IDisposable)trackPositions)?.Dispose();
				}
			}
			catch (Exception ex)
			{
				// одно бросающее здание не роняет весь обход: пропуск закроет ближайшая
				// перестройка индекса — раньше это исключение роняло и хостовый ответ
				// DependencyQuery целиком (клиент уходил в таймаут-бэкофф)
				MpLog.Swallowed("ModEntry.LiveBuildingOwners: building", ex);
			}
		}
		return owners;
	}

	internal static HashSet<string> Keys()
	{
		var owners = Owners();
		var keys = new HashSet<string>();
		foreach (var owner in owners)
		{
			keys.Add(owner.key);
		}
		return keys;
	}

	// один проход по миру убирает из набора ключи, у которых есть живой хозяин: origin
	// здания или клетка трека (та же пара ключей, что строит Owners).
	// fail-closed паритет BuildLiveDependencyIndex: сбой обхода — ключи остаются
	// «не найдены», отложка подождёт следующий проход
	internal static void RemoveLive(HashSet<(int AssetId, int X, int Y, int Z)> keys)
	{
		try
		{
			var buildings = LazyManager<BuildingManager>.Current.GetAll();
			for (int i = 0; i < buildings.Count && keys.Count > 0; i++)
			{
				var building = buildings[i];
				if (building == null || !building.IsBuilt || building.IsDestroyed)
				{
					continue;
				}
				try
				{
					keys.Remove((building.AssetId, building.Position.X, building.Position.Y, building.Position.Z));
					if (building is not Track)
					{
						continue;
					}
					var trackPositions = building.TakeXzPositions();
					try
					{
						for (int j = 0; j < trackPositions.Count; j++)
						{
							keys.Remove((building.AssetId, trackPositions[j].X, building.Position.Y, trackPositions[j].Z));
						}
					}
					finally
					{
						((IDisposable)trackPositions)?.Dispose();
					}
				}
				catch (Exception ex)
				{
					// то же правило, что Owners: одно бросающее здание не
					// роняет обход — его ключи останутся в наборе, отложка подождёт
					MpLog.Swallowed("ModEntry.ProbeLiveRefKeys: building", ex);
				}
			}
		}
		catch (Exception exProbe)
		{
			MpLog.Error($"ProbeLiveRefKeys failed: {exProbe.Message}");
		}
	}
}
