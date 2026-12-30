using System;
using System.Collections.Generic;
using System.Linq;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools.Builder;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;
// Пути, встроенные в здание: ленты погрузчика, фильтра, накопителя и завода, рельсы и дороги станций и депо.
// Их создаёт рецепт здания, поэтому искать их в мире по ссылкам заявки нельзя — до постройки их там нет.
public static partial class BuildingExtraSync
{
	/// <summary>Ставит ли здание свои пути само.</summary>
	internal static bool HasOwnTracks(Building building)
	{
		return building is ConveyorOperator or VehicleDepot or VehicleStation;
	}

	/// <summary>Намерение гостя на хосте: пути здания и перестройка соседей — как у инструмента
	/// игры. null — поставить нельзя, причина в problem; само здание снимает вызывающий.</summary>
	internal static OwnTracks JoinOwnTracks(Building building, BuildingRecipe recipe, out TrackSegmentDto[] replaced, out string problem)
	{
		replaced = null;
		var tracks = new OwnTracks(building, recipe);
		problem = tracks.Join() ? ForeignReplacement(tracks) : "track_occupied";
		if (problem != null)
		{
			tracks.Discard();
			return null;
		}
		tracks.Accept();
		LinkOwnTracks(building, recipe, tracks);
		var standing = tracks.Items("_tracksToRemove");
		replaced = ConvertToSegmentDtos(standing);
		foreach (var piece in standing)
		{
			NoteRemovedPiece(piece);
		}
		tracks.RemoveReplaced();
		return tracks;
	}

	/// <summary>Подтверждение хоста: ленты берутся из рецепта, а крайние куски подгоняются под
	/// вид, в котором они стоят у хоста.</summary>
	internal static void ShapeOperatorConveyors(ConveyorOperator building, ConveyorOperatorRecipe recipe, BuildingExtraDto extra)
	{
		if (extra?.RemovedEmbeddedTracks != null && extra.RemovedEmbeddedTracks.Length != 0)
		{
			ProcessRemovedEmbeddedTracks(building, extra);
		}
		var tracks = new OwnTracks(building, recipe);
		tracks.Accept();
		LinkOwnTracks(building, recipe, tracks);
		tracks.RemoveReplaced();
		if (extra?.EmbeddedTracks == null)
		{
			return;
		}
		foreach (var conveyor in recipe.Conveyors)
		{
			if (conveyor.RebuildMode == RebuildMode.Handle)
			{
				FitToHost(building, tracks.Of(conveyor), extra.EmbeddedTracks);
			}
		}
	}

	/// <summary>Есть ли у здания все его выходы и входы.</summary>
	internal static bool HasSpawnConnections(Building building)
	{
		if (building is not ConveyorOperator conveyors)
		{
			return building is VehicleDepot depot ? depot.SpawnConnection != null : building is not VehicleStation station || station.Platforms?.Length > 0;
		}
		var connections = conveyors.SpawnConnections;
		return connections != null && connections.Length != 0 && Array.IndexOf(connections, null) < 0;
	}

	/// <summary>Сохранение, где у завода или погрузчика входы и выходы потеряны: ленты здания стоят на
	/// своих местах, а само оно о них не знает и груз не берёт. Какая лента чья, говорит рецепт.</summary>
	internal static void RepairLostConnections()
	{
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < buildings.Count; i++)
		{
			if (buildings[i] is ConveyorOperator building && building.IsBuilt && !HasSpawnConnections(building)
				&& ResolveRecipe(building.AssetId, null, out _) is ConveyorOperatorRecipe recipe)
			{
				RepairConnections(building, recipe);
			}
		}
	}

	private static void RepairConnections(ConveyorOperator building, ConveyorOperatorRecipe recipe)
	{
		var pieces = OwnTracks.Children(building);
		var connections = new List<TrackConnection>();
		foreach (var conveyor in recipe.Conveyors)
		{
			if (!conveyor.SpawnConnection.HasValue)
			{
				continue;
			}
			var piece = pieces.Find(child => StandsBy(child, conveyor, building));
			if (piece == null)
			{
				MpLog.Info($"CONVEYOR-REPAIR: {building.AssetId}@{building.Position} has no conveyor of its own at {conveyor.Position}");
				return;
			}
			connections.Add(piece.GetConnection(conveyor.SpawnConnection.Value));
		}
		if (connections.Count > 0)
		{
			building.SpawnConnections = connections.ToArray();
			MpLog.Info($"CONVEYOR-REPAIR: {building.AssetId}@{building.Position} connected again, {connections.Count} end(s)");
		}
	}

	// место и поворот — как их считает инструмент игры
	private static bool StandsBy(Track piece, ConveyorOperatorConveyor conveyor, ConveyorOperator building)
	{
		var turned = building.Rotation;
		var translation = BuildingHelper.GetTranslation(building.GetSize(BuildingRotation.Rotate0), turned);
		return piece.AssetId == conveyor.AssetId
			&& piece.Rotation == conveyor.Rotation.Add(turned)
			&& piece.Position == building.Position + conveyor.Position.Rotate(turned, translation)
				- BuildingHelper.GetTranslation(piece.GetSize(conveyor.Rotation), turned);
	}

	/// <summary>Все пути здания, как они стоят сейчас: крайние куски уже состыкованы с соседями.</summary>
	internal static void CaptureOwnTracks(Building building, BuildingExtraDto extra)
	{
		var pieces = OwnTracks.Children(building);
		if (pieces.Count > 0)
		{
			extra.EmbeddedTracks = ConvertToSegmentDtos(pieces);
			extra.EmbeddedTrackKind = KindOf(pieces[0]);
		}
	}

	private static IEnumerable<BuildingRecipeTrack> TracksOf(BuildingRecipe recipe)
	{
		return recipe.Roads.Concat<BuildingRecipeTrack>(recipe.Rails).Concat(recipe.Conveyors).Concat(recipe.Pipes);
	}

	private static void LinkOwnTracks(Building building, BuildingRecipe recipe, OwnTracks tracks)
	{
		foreach (var piece in TracksOf(recipe))
		{
			tracks.Of(piece).Company = building.Company;
		}
		if (building is ConveyorOperator conveyors)
		{
			conveyors.SpawnConnections = TracksOf(recipe).OfType<ConveyorOperatorConveyor>().Where(piece => piece.SpawnConnection.HasValue)
				.Select(piece => tracks.Of(piece).GetConnection(piece.SpawnConnection.Value)).ToArray();
		}
		else if (building is VehicleDepot depot)
		{
			foreach (var piece in TracksOf(recipe))
			{
				var (spawn, despawn) = DepotEnds(piece);
				depot.SpawnConnection = spawn.HasValue ? tracks.Of(piece).GetConnection(spawn.Value) : depot.SpawnConnection;
				depot.DespawnConnection = despawn.HasValue ? tracks.Of(piece).GetConnection(despawn.Value) : depot.DespawnConnection;
			}
		}
		else if (building is VehicleStation station)
		{
			SetPlatforms(station, TracksOf(recipe).Where(piece => PlatformOf(piece).Index.HasValue).GroupBy(piece => PlatformOf(piece).Index.Value)
				.Select(platform => PlatformFrom(station, platform, tracks)).ToArray());
		}
	}

	private static (int? Spawn, int? Despawn) DepotEnds(BuildingRecipeTrack piece)
	{
		return piece switch
		{
			RoadDepotRecipe.RoadDepotRecipeRoad road => (road.SpawnConnectionIndex, road.DespawnConnectionIndex),
			RailDepotRecipe.RailDepotRecipeRail rail => (rail.SpawnConnectionIndex, rail.DespawnConnectionIndex),
			_ => (null, null)
		};
	}

	private static (int? Index, int[] Stops) PlatformOf(BuildingRecipeTrack piece)
	{
		return piece switch
		{
			RoadStationRecipe.RoadStationRecipeRoad road => (road.TrackIndex, road.Stops),
			RailStationRecipe.RailStationRecipeRail rail => (rail.TrackIndex, rail.Stops),
			_ => (null, null)
		};
	}

	// как VehicleStationBuilderTool.GetPlatforms: первая остановка по порядку рецепта — Stop1, вторая — Stop2
	private static VehicleStationPlatform PlatformFrom(VehicleStation station, IEnumerable<BuildingRecipeTrack> pieces, OwnTracks tracks)
	{
		var stops = pieces.SelectMany(piece => (PlatformOf(piece).Stops ?? Array.Empty<int>()).Select(stop => tracks.Of(piece).GetConnection(stop))).ToList();
		return new VehicleStationPlatform
		{
			VehicleStation = station,
			Stop1 = stops.ElementAtOrDefault(0),
			Stop2 = stops.ElementAtOrDefault(1),
			Tracks = pieces.Select(tracks.Of).ToArray()
		};
	}

	// Раздельные компании: перестраивать чужой путь нельзя. null — чужих нет
	private static string ForeignReplacement(OwnTracks tracks)
	{
		if (ModEntry.ReplayingJournal || !CompanyRegistry.IsSeparate)
		{
			return null;
		}
		var actor = MpOpContext.ActorCompany();
		var standing = tracks.Touched();
		for (int i = 0; i < standing.Count; i++)
		{
			if (!OwnershipPolicy.CanModify(actor, standing[i]))
			{
				return OwnershipPolicy.DenyReason(actor, standing[i]);
			}
		}
		return null;
	}

	private static void FitToHost(ConveyorOperator building, Track piece, TrackSegmentDto[] hostPieces)
	{
		var position = piece.Position;
		var wanted = Array.Find(hostPieces, segment => segment != null && segment.AssetId == piece.AssetId
			&& segment.X == position.X && segment.Y == position.Y && segment.Z == position.Z);
		if (wanted != null && TrackSync.SegmentMatches(piece, wanted))
		{
			return;
		}
		// нет в списке — к зданию уже подвели ленту, и этот кусок у хоста стоит сам по себе
		piece.Remove(true);
		if (wanted != null)
		{
			var fitted = TrackSync.TakePiece(TrackKind.Conveyor, wanted);
			fitted.Company = building.Company;
			fitted.Parent = building;
		}
	}

	internal static void AddTrackItems(List<Track> tracks, BuilderToolHandler handler, string fieldName)
	{
		var items = TrackItemsOf(handler, fieldName);
		if (items != null)
		{
			tracks.AddRange(items.OfType<Track>().Where(track => track != null));
		}
	}
}
