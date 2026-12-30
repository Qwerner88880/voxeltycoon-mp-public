using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools;
using VoxelTycoon.Tools.Builder;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Пути, которые здание ставит вместе с собой: ленты завода, рельсы станции, дорога депо. Работают
/// обработчики из инструмента игры — они же стыкуют крайние куски с путями, которые уже стоят рядом, и
/// перестраивают соседей. Здание к этому времени стоит на своей клетке и повёрнуто: места путей считаются
/// от него.</summary>
internal sealed class OwnTracks
{
	private readonly BuilderToolRoadHandler _roads = new();

	private readonly BuilderToolRailHandler _rails = new();

	private readonly BuilderToolConveyorHandler _conveyors = new();

	private readonly BuilderToolPipeHandler _pipes = new();

	private readonly BuilderToolHandler[] _handlers;

	private readonly Building _building;

	internal OwnTracks(Building building, BuildingRecipe recipe)
	{
		_building = building;
		_handlers = new BuilderToolHandler[] { _roads, _rails, _conveyors, _pipes };
		_roads.SetRecipes(recipe.Roads);
		_rails.SetRecipes(recipe.Rails);
		_conveyors.SetRecipes(recipe.Conveyors);
		_pipes.SetRecipes(recipe.Pipes);
		// копии, созданные вместе со зданием из рецепта, не нужны: иначе путей будет вдвое больше
		foreach (var copy in Children(building))
		{
			copy.Parent = null;
			UnityEngine.Object.Destroy(copy.gameObject);
		}
		using (ScopedCompany.Push(building.Company))
		{
			foreach (var handler in _handlers)
			{
				handler.PlaceGhost(building);
			}
		}
	}

	internal Track Of(BuildingRecipeTrack piece)
	{
		return piece switch
		{
			BuildingRecipeRoad road => _roads.GetTrack(road),
			BuildingRecipeRail rail => _rails.GetTrack(rail),
			BuildingRecipeConveyor conveyor => _conveyors.GetTrack(conveyor),
			BuildingRecipePipe pipe => _pipes.GetTrack(pipe),
			_ => null
		};
	}

	internal static List<Track> Children(Building building)
	{
		var pieces = new List<Track>();
		for (int i = 0; i < building.ChildrenCount; i++)
		{
			if (building.GetChild(i) is Track piece)
			{
				pieces.Add(piece);
			}
		}
		return pieces;
	}

	/// <summary>Состыковать с соседями. false — под стыком едет транспорт или стоит переезд.</summary>
	internal bool Join()
	{
		bool fits = true;
		foreach (var handler in _handlers)
		{
			fits &= handler.ValidateGhost(0.0, _building.HintPosition);
		}
		return fits;
	}

	/// <summary>Стоящие куски, которые заменит здание или перестроит стык: до Accept.</summary>
	internal UniqueList<Building> Touched()
	{
		var standing = new UniqueList<Building>();
		foreach (var handler in _handlers)
		{
			handler.GetWhiteList(standing);
		}
		return standing;
	}

	internal void Accept()
	{
		foreach (var handler in _handlers)
		{
			handler.OnValidated(_building, true);
		}
	}

	internal void Discard()
	{
		LazyManager<ToolHintManager>.Current.Hide();
		foreach (var handler in _handlers)
		{
			handler.OnValidated(_building, false);
			handler.RemoveGhost(_building);
		}
	}

	/// <summary>Снять замещаемые куски. Получатели узнают их из подтверждения постройки, отдельный снос не рассылается.</summary>
	internal List<Track> RemoveReplaced()
	{
		var replaced = Items("_tracksToRemove");
		bool suppressSend = DemolitionSync.SuppressSend;
		DemolitionSync.SuppressSend = true;
		try
		{
			foreach (var handler in _handlers)
			{
				handler.OnBuildingGhost(_building);
			}
		}
		finally
		{
			DemolitionSync.SuppressSend = suppressSend;
		}
		return replaced;
	}

	internal List<Track> Items(string fieldName)
	{
		var tracks = new List<Track>();
		foreach (var handler in _handlers)
		{
			BuildingExtraSync.AddTrackItems(tracks, handler, fieldName);
		}
		return tracks;
	}

	/// <summary>Соседние куски, которые перестроились под новое здание (конец ленты стал её продолжением,
	/// дорога — перекрёстком). Инструмент игры строит их сразу после здания.</summary>
	internal void BuildNeighbors()
	{
		var neighbors = Items("_tracksToBuild").FindAll(piece => piece.Parent == null && !piece.IsBuilt);
		bool suppressSend = DemolitionSync.SuppressSend;
		DemolitionSync.SuppressSend = true;
		try
		{
			foreach (var handler in _handlers)
			{
				handler.BuildGhost(_building);
			}
		}
		finally
		{
			DemolitionSync.SuppressSend = suppressSend;
		}
		foreach (var piece in neighbors)
		{
			MutationJournal.NoteBuiltTrack(BuildCapture.RefOf(piece));
		}
	}
}
