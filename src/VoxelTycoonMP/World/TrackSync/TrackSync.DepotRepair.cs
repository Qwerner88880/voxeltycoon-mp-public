using System;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;
// Починка депо после перестройки путей: выезд должен снова указывать на существующий путь.
public static partial class TrackSync
{
	private static void RepairDepotJunctions()
	{
		try
		{
			// GetAll() без генерика — нулевая аллокация (обёртка живого списка зданий),
			// тогда как GetAll<T> на каждый вызов гонит LINQ Select/OfType/ToList по всему
			// словарю и аллоцирует список; состав _buildings и _idToBuilding одинаков
			// (Register/Unregister ведут оба). Тот же паттерн, что FlattenNearBuild.
			var buildings = LazyManager<BuildingManager>.Current.GetAll();
			for (int i = 0; i < buildings.Count; i++)
			{
				if (buildings[i] is VehicleDepot depot)
				{
					RepairDepot(depot);
				}
			}
			// Снесённое навсегда-сломанным депо не приходит в GetAll и починиться уже не
			// может: без чистки _repairFailLogged держал бы сильную ссылку на уничтоженный
			// объект до конца сессии (снятие было только при успешной починке и в
			// ResetSessionState). == null — fake-null после Destroy(gameObject),
			// IsDestroyed — флаг игры, как в ModEntry.Dependencies
			if (Session.Current.RepairFailLogged.Count > 0)
			{
				Session.Current.RepairFailLogged.RemoveWhere(depot => depot == null || depot.IsDestroyed);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"RepairDepotJunctions failed: {ex.Message}");
		}
	}

	internal static bool IsSaneConnection(TrackConnection c)
	{
		if (c == null || c.Track == null || !c.Track.IsBuilt)
		{
			return false;
		}
		try
		{
			var position = c.Position;
			if (float.IsNaN(position.x)
				|| float.IsNaN(position.y)
				|| float.IsNaN(position.z)
				|| float.IsInfinity(position.x)
				|| float.IsInfinity(position.y)
				|| float.IsInfinity(position.z))
			{
				return false;
			}
			if (position.sqrMagnitude > 1000000f)
			{
				return false;
			}
			return true;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TrackSync.IsSaneConnection", swallowed);
			return false;
		}
	}

	// Депо ездит только по своему виду пути: рецепт депо в игре строит выезды
	// из рельсов/дорог своего вида (RailDepotRecipe/RoadDepotRecipe), RailDepot
	// делает жёсткий каст (RailConnection).BlockIsOpen, RoadDepot читает
	// SpawnConnection.Track. Замена на чужой вид — InvalidCastException при
	// выпуске поезда/машина на рельсе, а sane-связь повторно не перепривязывается.
	// null = вид депо не распознан (сторонний подкласс VehicleDepot) — не фильтруем.
	private static TrackKind? DepotTrackKindOf(VehicleDepot depot)
	{
		if (depot is RailDepot)
		{
			return TrackKind.Rail;
		}
		if (depot is RoadDepot)
		{
			return TrackKind.Road;
		}
		return null;
	}

	// Кандидат подходит депо, если его вид пути совпадает (null — вид неизвестен, без фильтра).
	private static bool TrackMatchesDepotKind(Track track, TrackKind? kind)
	{
		return kind == null || KindOfTrack(track) == kind;
	}

	// Связь жива И ведёт на путь нужного депо вида. Бросок читения трактуется как
	// непригодность: такая связь не может служить выездом.
	private static bool ConnectionUsableByDepot(TrackConnection connection, TrackKind? kind)
	{
		if (kind == null)
		{
			return true;
		}
		try
		{
			return connection != null && connection.Track != null && KindOfTrack(connection.Track) == kind;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TrackSync.ConnectionUsableByDepot", swallowed);
			return false;
		}
	}

	private static TrackConnection FindNearbyDepotConnection(VehicleDepot depot, TrackConnection dead)
	{
		try
		{
			var searchOrigin = (Vector3)depot.Position;
			bool fromDeadJoint = false;
			Vector3 delta;
			try
			{
				var position = dead.Position;
				delta = position - searchOrigin;
				if (delta.sqrMagnitude > 1f)
				{
					searchOrigin = position;
					fromDeadJoint = true;
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"TrackSync.FindNearbyDepotConnection failed: {ex.Message}");
			}
			var depotKind = DepotTrackKindOf(depot);
			var depotCell = depot.Position;
			TrackConnection best = null;
			float bestSqrDistance = float.MaxValue;
			for (int i = -6; i <= 6; i++)
			{
				for (int j = -6; j <= 6; j++)
				{
					var buildingsHere = Manager<WorldManager>.Current.TakeBuildings(new Xyz(depotCell.X + i, depotCell.Y, depotCell.Z + j));
					try
					{
						for (int k = 0; k < buildingsHere.Count; k++)
						{
							var building = buildingsHere[k];
							var track = building as Track;
							if (track == null || !track.IsBuilt || track.Parent != null)
							{
								continue;
							}
							// чужой вид пути депо не пригоден (см. DepotTrackKindOf)
							if (!TrackMatchesDepotKind(track, depotKind))
							{
								continue;
							}
							for (int l = 0; l < track.ConnectionCount; l++)
							{
								var connection = track.GetConnection(l);
								if (IsSaneConnection(connection))
								{
									delta = connection.Position - searchOrigin;
									float sqrDistance = delta.sqrMagnitude;
									if (sqrDistance < bestSqrDistance && sqrDistance < 64f)
									{
										bestSqrDistance = sqrDistance;
										best = connection;
									}
								}
							}
						}
					}
					finally
					{
						((IDisposable)buildingsHere)?.Dispose();
					}
				}
			}
			if (best != null)
			{
				MpLog.Info(
					$"FindNearbyDepotConnection: depot {depot.Position} latched onto {depotKind?.ToString() ?? "track"} connection at distance "
						+ $"{Mathf.Sqrt(bestSqrDistance):0.#}{(fromDeadJoint ? " (from dead joint)" : " (from depot center)")}");
			}
			return best;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TrackSync.FindNearbyDepotConnection", swallowed);
			return null;
		}
	}

	public static bool RepairDepot(VehicleDepot depot)
	{
		if (depot == null)
		{
			return false;
		}
		try
		{
			var depotKind = DepotTrackKindOf(depot);
			var spawnConnection = depot.SpawnConnection;
			// чужой вид пути — та же поломка: sane-связь раньше не перепривязывалась
			// никогда, и депо навсегда оставалось на рельсе/дороге не своего вида
			bool spawnBroken = !IsSaneConnection(spawnConnection) || !ConnectionUsableByDepot(spawnConnection, depotKind);
			var despawnConnection = depot.DespawnConnection;
			bool despawnBroken = spawnBroken
				|| !IsSaneConnection(despawnConnection)
				|| !ConnectionUsableByDepot(despawnConnection, depotKind);
			if (!spawnBroken && !despawnBroken)
			{
				return true;
			}
			if (spawnBroken)
			{
				var replacement = ResolveReplacementConnection(spawnConnection, depotKind);
				replacement ??= FindNearbyConnection(spawnConnection, depotKind);
				replacement ??= FindNearbyDepotConnection(depot, spawnConnection);
				if (replacement == null)
				{
					if (Session.Current.RepairFailLogged.Add(depot))
					{
						MpLog.Error(
							$"RepairDepot: no {depotKind?.ToString() ?? "track"} to reconnect depot at {depot.Position} — постройте "
								+ "дорогу/рельс вплотную к выезду депо, стык починится сам");
					}
					return false;
				}
				depot.SpawnConnection = replacement;
				spawnConnection = replacement;
				Session.Current.RepairFailLogged.Remove(depot);
				MpLog.Info($"RepairDepot: depot {depot.Id} spawn connection rebound (no adoption)");
			}
			if (despawnBroken && IsSaneConnection(spawnConnection))
			{
				depot.DespawnConnection = spawnConnection.InnerConnection;
			}
			return true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"RepairDepot failed: {ex.Message}");
			return false;
		}
	}

	private static TrackConnection FindNearbyConnection(TrackConnection dead, TrackKind? depotKind)
	{
		if (dead == null)
		{
			return null;
		}
		try
		{
			var position = dead.Position;
			int cellX = Mathf.RoundToInt(position.x);
			int cellY = Mathf.RoundToInt(position.y);
			int cellZ = Mathf.RoundToInt(position.z);
			TrackConnection best = null;
			float bestSqrDistance = 25f;
			for (int i = -3; i <= 3; i++)
			{
				for (int j = -3; j <= 3; j++)
				{
					if (i == 0 && j == 0)
					{
						continue;
					}
					var buildingsHere = Manager<WorldManager>.Current.TakeBuildings(new Xyz(cellX + i, cellY, cellZ + j));
					try
					{
						for (int k = 0; k < buildingsHere.Count; k++)
						{
							var building = buildingsHere[k];
							var track = building as Track;
							if (track == null || !track.IsBuilt)
							{
								continue;
							}
							// чужой вид пути депо не пригоден (см. DepotTrackKindOf)
							if (!TrackMatchesDepotKind(track, depotKind))
							{
								continue;
							}
							for (int l = 0; l < track.ConnectionCount; l++)
							{
								var connection = track.GetConnection(l);
								if (IsSaneConnection(connection))
								{
									var offset = connection.Position - position;
									float sqrDistance = offset.sqrMagnitude;
									if (sqrDistance < bestSqrDistance)
									{
										bestSqrDistance = sqrDistance;
										best = connection;
									}
								}
							}
						}
					}
					finally
					{
						((IDisposable)buildingsHere)?.Dispose();
					}
				}
			}
			return best;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TrackSync.FindNearbyConnection", swallowed);
			return null;
		}
	}

	private static TrackConnection ResolveReplacementConnection(TrackConnection dead, TrackKind? depotKind)
	{
		if (dead == null || dead.Track == null)
		{
			return null;
		}
		try
		{
			var deadRef = BuildCapture.RefOf(dead.Track);
			Track replacementTrack = null;
			var building = BuildCapture.FindByRef(deadRef);
			var candidate = building as Track;
			if (candidate != null && candidate.IsBuilt && candidate != dead.Track && TrackMatchesDepotKind(candidate, depotKind))
			{
				replacementTrack = candidate;
			}
			if (replacementTrack == null)
			{
				replacementTrack = FindBuiltTrackAt(deadRef, dead.Track, depotKind);
			}
			if (replacementTrack == null)
			{
				return null;
			}
			try
			{
				return replacementTrack.GetConnection(dead.Index);
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"TrackSync.ResolveReplacementConnection: replacementTrack.GetConnection failed: {ex.Message}");
			}
			return ClosestConnection(replacementTrack, dead);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TrackSync.ResolveReplacementConnection", swallowed);
			return null;
		}
	}

	private static Track FindBuiltTrackAt(BuildingRefDto oldRef, Track deadTrack, TrackKind? depotKind)
	{
		try
		{
			var buildingsHere = Manager<WorldManager>.Current.TakeBuildings(new Xyz(oldRef.X, oldRef.Y, oldRef.Z));
			try
			{
				for (int i = 0; i < buildingsHere.Count; i++)
				{
					var building = buildingsHere[i];
					var track = building as Track;
					if (track != null && track != deadTrack && track.ConnectionCount > 0 && TrackMatchesDepotKind(track, depotKind)
						&& IsSaneConnection(track.GetConnection(0)))
					{
						return track;
					}
				}
			}
			finally
			{
				((IDisposable)buildingsHere)?.Dispose();
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"TrackSync.FindBuiltTrackAt failed: {ex.Message}");
		}
		return null;
	}

	private static TrackConnection ClosestConnection(Track track, TrackConnection dead)
	{
		try
		{
			var position = dead.Position;
			TrackConnection closest = null;
			float bestSqrDistance = float.MaxValue;
			for (int i = 0; i < track.ConnectionCount; i++)
			{
				var connection = track.GetConnection(i);
				var offset = connection.Position - position;
				float sqrDistance = offset.sqrMagnitude;
				if (sqrDistance < bestSqrDistance)
				{
					bestSqrDistance = sqrDistance;
					closest = connection;
				}
			}
			return closest;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TrackSync.ClosestConnection", swallowed);
			return null;
		}
	}
}
