using System;
using System.Collections.Generic;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools.Builder;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoon.Tracks.Pipes;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// VT205-15: ссылки BuildIntent.Extra (выезды депо, остановки/пути платформ,
// конвейерные соединения) раньше только резолвились — без проверки владельца,
// вида пути и принадлежности рецепту. Гость привязывал своё здание к чужому
// пути/платформе. Валидация идёт на HostApplySide ДО ApplyExtra (до мутаций Extra).
public static partial class BuildingExtraSync
{
	private sealed class ExtraRefContext
	{
		public TrackKind? ExpectedKind;

		public HashSet<string> RecipeEmbeddedKeys;

		public CompanyRecord Actor;
	}

	private static string TrackRefKey(TrackRefDto reference)
	{
		return $"{reference.AssetId}@{reference.X},{reference.Y},{reference.Z} r{reference.Rotation}";
	}

	private static TrackRefDto ToTrackRef(BuildingRefDto reference)
	{
		return new TrackRefDto
		{
			AssetId = reference.AssetId,
			X = reference.X,
			Y = reference.Y,
			Z = reference.Z,
			Rotation = reference.Rotation,
			Shape = reference.Shape
		};
	}

	private static bool ExtraTrackMatchesKind(Track track, TrackKind? expectedKind)
	{
		if (!expectedKind.HasValue || track == null)
		{
			return true;
		}
		return expectedKind.Value switch
		{
			TrackKind.Rail => track is Rail,
			TrackKind.Road => track is Road,
			TrackKind.Conveyor => track is Conveyor,
			TrackKind.Pipe => track is Pipe,
			_ => true
		};
	}

	// Вид пути, к которому здание вправе привязываться: депо/станция — только
	// свои рельсы/дороги, конвейерный оператор — только конвейеры.
	private static TrackKind? ExpectedExtraTrackKind(Building building)
	{
		if (building is RailStation || building is RailDepot)
		{
			return TrackKind.Rail;
		}
		if (building is RoadStation || building is RoadDepot)
		{
			return TrackKind.Road;
		}
		if (building is ConveyorOperator)
		{
			return TrackKind.Conveyor;
		}
		return null;
	}

	// Число платформ, которое строит рецепт: у рельсовой станции — по одной на
	// полосу ширины (RailStationRecipe.Width), у дорожной — по числу различных
	// TrackIndex в Roads. -1 = рецепт не даёт ожидания (не ограничиваем).
	internal static int ExpectedPlatformCount(BuildingRecipe recipe)
	{
		if (recipe is RailStationRecipe railStationRecipe)
		{
			return railStationRecipe.Width > 0 ? railStationRecipe.Width : -1;
		}
		if (recipe is RoadStationRecipe roadStationRecipe)
		{
			var roads = roadStationRecipe.Roads;
			if (roads == null)
			{
				return -1;
			}
			var indices = new HashSet<int>();
			for (int i = 0; i < roads.Length; i++)
			{
				if (roads[i] != null && roads[i].TrackIndex.HasValue)
				{
					indices.Add(roads[i].TrackIndex.Value);
				}
			}
			return indices.Count;
		}
		return -1;
	}

	// Ссылка обязана водить либо на уже стоящий СВОБОДНЫЙ путь актора (не
	// parented — встроенный путь чужого здания сносить/переиспользовать нельзя),
	// либо на путь из рецепта ЭТОГО здания, который будет построен этой же
	// операцией (EmbeddedTracks станции/депо или дочерние пути конвейерного
	// оператора). Возвращает найденный существующий Track (или null для pending).
	private static bool ValidateExtraTrackRef(TrackRefDto reference, ExtraRefContext ctx, string what,
		out Track existingTrack, out string problem)
	{
		existingTrack = null;
		problem = null;
		if (reference == null)
		{
			problem = "apply_error";
			return false;
		}
		string key = TrackRefKey(reference);
		var found = BuildCapture.FindByRef(new BuildingRefDto
		{
			AssetId = reference.AssetId,
			X = reference.X,
			Y = reference.Y,
			Z = reference.Z,
			Rotation = reference.Rotation,
			Shape = reference.Shape
		});
		if (found != null)
		{
			existingTrack = found as Track;
			if (existingTrack == null)
			{
				MpLog.Info($"BUILD-EXTRA-DENIED: {what} ref is not a track (asset {reference.AssetId} @ {reference.X},{reference.Z})");
				problem = "apply_error";
				return false;
			}
			if (existingTrack.Parent != null)
			{
				MpLog.Info($"BUILD-EXTRA-DENIED: {what} ref is a parented piece of another building @ {reference.X},{reference.Z}");
				problem = "track_occupied";
				return false;
			}
			if (!ExtraTrackMatchesKind(existingTrack, ctx.ExpectedKind))
			{
				MpLog.Info($"BUILD-EXTRA-DENIED: {what} ref has wrong track kind for {ctx.ExpectedKind} @ {reference.X},{reference.Z}");
				problem = "apply_error";
				return false;
			}
			if (!ModEntry.ReplayingJournal && !OwnershipPolicy.CanModify(ctx.Actor, existingTrack))
			{
				MpLog.Info(
					$"OWNERSHIP-DENIED build extra {what}: track @ {reference.X},{reference.Z} actor '{(ctx.Actor != null ? ctx.Actor.Name : "<unresolved>")}'");
				problem = ctx.Actor == null ? "no_company_assignment" : OwnershipPolicy.DenyReason(ctx.Actor, existingTrack);
				return false;
			}
			return true;
		}
		if (ctx.RecipeEmbeddedKeys != null && ctx.RecipeEmbeddedKeys.Contains(key))
		{
			return true;
		}
		MpLog.Info($"BUILD-EXTRA-DENIED: {what} ref does not resolve to an owned or recipe-embedded track @ {reference.X},{reference.Z}");
		problem = "apply_error";
		return false;
	}

	private static bool ValidateExtraConnectionRef(TrackRefDto reference, ExtraRefContext ctx, string what, out string problem)
	{
		problem = null;
		if (!ValidateExtraTrackRef(reference, ctx, what, out var track, out problem))
		{
			return false;
		}
		if (track != null)
		{
			int index = reference.ConnectionIndex;
			if (index < 0 || index >= track.ConnectionCount)
			{
				MpLog.Info($"BUILD-EXTRA-DENIED: {what} connection index {index} out of range (count={track.ConnectionCount})");
				problem = "apply_error";
				return false;
			}
			if (track.GetConnection(index) == null)
			{
				MpLog.Info($"BUILD-EXTRA-DENIED: {what} connection {index} resolved to null");
				problem = "apply_error";
				return false;
			}
		}
		return true;
	}

	private static bool ValidatePlatform(int platformIndex, PlatformDto platform, ExtraRefContext ctx, out string problem)
	{
		problem = null;
		if (platform == null)
		{
			MpLog.Info($"BUILD-EXTRA-DENIED: StationPlatforms[{platformIndex}] == null");
			problem = "apply_error";
			return false;
		}
		HashSet<string> platformTrackKeys = null;
		if (platform.Tracks != null)
		{
			if (platform.Tracks.Length > 64)
			{
				MpLog.Info($"BUILD-EXTRA-DENIED: platform[{platformIndex}].Tracks {platform.Tracks.Length} > 64");
				problem = "apply_error";
				return false;
			}
			platformTrackKeys = new HashSet<string>();
			for (int j = 0; j < platform.Tracks.Length; j++)
			{
				var reference = platform.Tracks[j];
				if (reference == null)
				{
					MpLog.Info($"BUILD-EXTRA-DENIED: platform[{platformIndex}].Tracks[{j}] == null");
					problem = "apply_error";
					return false;
				}
				var trackRef = ToTrackRef(reference);
				if (!ValidateExtraTrackRef(trackRef, ctx, $"platform[{platformIndex}].Tracks[{j}]", out _, out problem))
				{
					return false;
				}
				platformTrackKeys.Add(TrackRefKey(trackRef));
			}
		}
		for (int stopIndex = 0; stopIndex < 2; stopIndex++)
		{
			TrackRefDto stop = stopIndex == 0 ? platform.Stop1 : platform.Stop2;
			if (stop == null)
			{
				continue;
			}
			if (platformTrackKeys != null && platformTrackKeys.Count > 0 && !platformTrackKeys.Contains(TrackRefKey(stop)))
			{
				MpLog.Info($"BUILD-EXTRA-DENIED: platform[{platformIndex}].Stop{stopIndex + 1} is not on this platform's tracks");
				problem = "apply_error";
				return false;
			}
			if (!ValidateExtraConnectionRef(stop, ctx, $"platform[{platformIndex}].Stop{stopIndex + 1}", out problem))
			{
				return false;
			}
		}
		return true;
	}

	private static bool ValidateStationPlatforms(Building building, BuildingRecipe recipe, BuildingExtraDto extra,
		ExtraRefContext ctx, out string problem)
	{
		problem = null;
		var platforms = extra.StationPlatforms;
		if (platforms == null)
		{
			return true;
		}
		if (!(building is VehicleStation))
		{
			MpLog.Info($"BUILD-EXTRA-DENIED: StationPlatforms on non-station {building.GetType().Name}");
			problem = "apply_error";
			return false;
		}
		if (platforms.Length > 16)
		{
			MpLog.Info($"BUILD-EXTRA-DENIED: StationPlatforms {platforms.Length} > 16");
			problem = "apply_error";
			return false;
		}
		int expectedPlatforms = ExpectedPlatformCount(recipe);
		if (expectedPlatforms >= 0 && platforms.Length != expectedPlatforms)
		{
			MpLog.Info($"BUILD-EXTRA-DENIED: StationPlatforms {platforms.Length} != recipe platforms {expectedPlatforms}");
			problem = "station_size_out_of_range";
			return false;
		}
		for (int i = 0; i < platforms.Length; i++)
		{
			if (!ValidatePlatform(i, platforms[i], ctx, out problem))
			{
				return false;
			}
		}
		return true;
	}

	private static bool ValidateDepotRefs(Building building, BuildingExtraDto extra, ExtraRefContext ctx, out string problem)
	{
		problem = null;
		if (extra.DepotSpawn == null && extra.DepotDespawn == null)
		{
			return true;
		}
		if (!(building is VehicleDepot))
		{
			MpLog.Info($"BUILD-EXTRA-DENIED: Depot refs on non-depot {building.GetType().Name}");
			problem = "apply_error";
			return false;
		}
		return ValidateExtraConnectionRef(extra.DepotSpawn, ctx, "DepotSpawn", out problem)
			&& ValidateExtraConnectionRef(extra.DepotDespawn, ctx, "DepotDespawn", out problem);
	}

	private static bool ValidateConveyorRefs(Building building, BuildingExtraDto extra, ExtraRefContext ctx, out string problem)
	{
		problem = null;
		var connections = extra.ConveyorSpawnConnections;
		if (connections == null)
		{
			return true;
		}
		if (!(building is ConveyorOperator))
		{
			MpLog.Info($"BUILD-EXTRA-DENIED: ConveyorSpawnConnections on non-conveyor-operator {building.GetType().Name}");
			problem = "apply_error";
			return false;
		}
		if (connections.Length > 64)
		{
			MpLog.Info($"BUILD-EXTRA-DENIED: ConveyorSpawnConnections {connections.Length} > 64");
			problem = "too_many_connector_conveyors";
			return false;
		}
		for (int i = 0; i < connections.Length; i++)
		{
			if (connections[i] == null)
			{
				MpLog.Info($"BUILD-EXTRA-DENIED: ConveyorSpawnConnections[{i}] == null");
				problem = "apply_error";
				return false;
			}
			if (!ValidateExtraConnectionRef(connections[i], ctx, $"ConveyorSpawnConnections[{i}]", out problem))
			{
				return false;
			}
		}
		return true;
	}

	internal static bool ValidateLocationName(BuildingExtraDto extra, out string problem)
	{
		problem = null;
		if (extra?.LocationName != null && !NetText.TryCleanName(extra.LocationName, out _))
		{
			MpLog.Info($"BUILD-EXTRA-DENIED: LocationName too long ({extra.LocationName.Length})");
			problem = "rename_too_long";
		}
		return problem == null;
	}

	/// <summary>Проверка ВСЕХ ссылок Extra на живой стороне хоста до мутаций.
	/// false = problem заполнен (MpOpContext.Reject сделает вызывающий).</summary>
	internal static bool ValidateRequestedExtra(NetMessage msg, Building building, BuildingRecipe recipe, out string problem)
	{
		problem = null;
		var extra = msg?.Extra;
		if (extra == null || building == null)
		{
			return true;
		}
		if (!ValidateLocationName(extra, out problem))
		{
			return false;
		}
		SetExpectedEmbedded(building);
		HashSet<string> recipeTracks = SnapshotExpectedEmbedded();
		ClearExpectedEmbedded();

		var ctx = new ExtraRefContext
		{
			Actor = building.Company != null ? CompanyRegistry.ByGameId(building.Company.Id) : null,
			ExpectedKind = ExpectedExtraTrackKind(building),
			RecipeEmbeddedKeys = recipeTracks ?? new HashSet<string>()
		};
		if (ctx.ExpectedKind.HasValue
			&& extra.EmbeddedTracks != null && extra.EmbeddedTracks.Length > 0
			&& extra.EmbeddedTrackKind != ctx.ExpectedKind.Value)
		{
			MpLog.Info($"BUILD-EXTRA-DENIED: EmbeddedTrackKind {extra.EmbeddedTrackKind} != expected {ctx.ExpectedKind.Value}");
			problem = "apply_error";
			return false;
		}
		return ValidateStationPlatforms(building, recipe, extra, ctx, out problem)
			&& ValidateDepotRefs(building, extra, ctx, out problem)
			&& ValidateConveyorRefs(building, extra, ctx, out problem);
	}
}
