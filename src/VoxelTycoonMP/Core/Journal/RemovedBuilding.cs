using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Cities;
using VoxelTycoon.Electricity;
using VoxelTycoon.Serialization;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Снесённая постройка целиком: сама, её пути и погрузчики — в том виде, в каком игра пишет их в сохранение.
/// Возвращает её та же операция игры, что читает здания при загрузке мира: с прежними номерами, содержимым складов
/// и заводов, платформами и выездами.</summary>
internal sealed class RemovedBuilding
{
	private sealed class Piece
	{
		public int Id;

		public int AssetId;

		public int[] Children;

		public int ParentId;

		public Xyz Position;

		public BuildingRotation Rotation;

		public byte[] State;

		public City City;

		public bool HadCover;

		public string AuthorGuid;

		public BuildingExtraDto Extra;

		// погрузчик, снесённый раньше своего склада: склад его в списке уже не держит
		public int StorageId;
	}

	private static readonly MethodInfo WriteState = AccessTools.Method(typeof(Building), "Write");

	private static readonly MethodInfo CollectVersions = AccessTools.Method(typeof(SchemaVersionCollection), "CollectVersions", Type.EmptyTypes);

	private static readonly MethodInfo SetSerializer = AccessTools.PropertySetter(typeof(SaveSerializer), nameof(SaveSerializer.Current));

	private static readonly MethodInfo SetVersions = AccessTools.PropertySetter(typeof(SaveSerializer), nameof(SaveSerializer.SchemaVersions));

	private static readonly FieldInfo LastBuildingId = AccessTools.Field(typeof(BuildingManager), "_lastId");

	private static readonly FieldInfo Cover = AccessTools.Field(typeof(Building), "_builtWithCover");

	private static readonly FieldInfo FirstCargo = AccessTools.Field(typeof(ConveyorConnection), "FirstObstacle");

	private static readonly MethodInfo RaiseBuilt = AccessTools.Method(typeof(BuildingManager), "RaiseBuildingBuiltEvent");

	private readonly List<Piece> _pieces = new();

	private BuildingRefDto _place;

	/// <summary>Чего вернуть нельзя. Пусто — постройка вернётся полностью.</summary>
	internal readonly List<string> Losses = new();

	/// <summary>Снять ДО сноса. null — такую постройку игра из записи не восстановит полностью.</summary>
	internal static RemovedBuilding Capture(Building root)
	{
		// опору сеть питания запоминает только при постройке, а не при загрузке
		if (root is Pole)
		{
			return null;
		}
		var removed = new RemovedBuilding { _place = BuildCapture.RefOf(root) };
		foreach (var building in WithDependents(root))
		{
			removed._pieces.Add(PieceOf(building));
			removed.NoteLosses(building);
		}
		return removed;
	}

	private static List<Building> WithDependents(Building root)
	{
		var all = new List<Building> { root };
		all.AddRange(BuildCapture.SnapshotDescendants(root));
		// погрузчики сносятся вместе со складом, хотя детьми ему не приходятся
		foreach (var storage in all.OfType<StorageNetworkBuilding>().ToList())
		{
			var connectors = storage.GetConnectors();
			for (int i = 0; i < connectors.Count; i++)
			{
				all.Add(connectors[i]);
				all.AddRange(BuildCapture.SnapshotDescendants(connectors[i]));
			}
		}
		return all.Where(building => building != null && building.IsBuilt).Distinct().ToList();
	}

	private static Piece PieceOf(Building building)
	{
		using var stream = new MemoryStream();
		using (var writer = new StateBinaryWriter(stream, leaveOpen: true))
		{
			WriteState.Invoke(building, new object[] { writer });
		}
		return new Piece
		{
			Id = building.Id,
			AssetId = building.AssetId,
			Children = Enumerable.Range(0, building.ChildrenCount).Select(index => building.GetChild(index).Id).ToArray(),
			ParentId = building.Parent != null ? building.Parent.Id : 0,
			Position = building.Position,
			Rotation = building.Rotation,
			State = stream.ToArray(),
			City = building.City,
			HadCover = (bool)Cover.GetValue(building),
			AuthorGuid = AuthorshipRegistry.AuthorOf(building),
			Extra = building is VehicleStation or VehicleDepot ? BuildingExtraSync.Capture(building) : null,
			StorageId = building is ConveyorConnector { StorageBuilding: not null } connector ? connector.StorageBuilding.Id : 0
		};
	}

	private void NoteLosses(Building building)
	{
		if (building is Conveyor conveyor && Enumerable.Range(0, conveyor.ConnectionCount).Any(end => FirstCargo.GetValue(conveyor.GetConnection(end)) != null))
		{
			Losses.Add("cargo on " + Describe(building));
		}
		else if (building is Store { Demand: not null })
		{
			Losses.Add("city demand of " + Describe(building));
		}
	}

	internal static string Describe(Building building)
	{
		return $"{building.GetType().Name}@{building.Position.X},{building.Position.Z}";
	}

	/// <summary>Вернуть снесённое подряд одной записью: ссылки построек друг на друга верны при любом порядке сноса.
	/// Исключение — мир остался неполным.</summary>
	internal static void Restore(List<RemovedBuilding> batch)
	{
		var manager = LazyManager<BuildingManager>.Current;
		var missing = new List<Piece>();
		foreach (var removed in batch)
		{
			// постройку успел вернуть другой шаг отката
			var standing = BuildCapture.FindByRef(removed._place);
			if (standing != null && standing.Id != removed._pieces[0].Id)
			{
				continue;
			}
			missing.AddRange(removed._pieces.Where(piece => !Stands(manager, piece.Id)));
		}
		if (missing.Count == 0)
		{
			return;
		}
		bool suppressSend = DemolitionSync.SuppressSend;
		DemolitionSync.SuppressSend = true;
		try
		{
			Read(manager, missing);
			foreach (var piece in missing)
			{
				Settle(manager, piece);
			}
			CityGrowthSync.SuppressRestore = true;
			foreach (var piece in missing)
			{
				RaiseBuilt.Invoke(manager, new object[] { manager.FindById(piece.Id) });
			}
		}
		finally
		{
			CityGrowthSync.SuppressRestore = false;
			DemolitionSync.SuppressSend = suppressSend;
		}
		MpLog.Info($"MUTATION-JOURNAL: {missing.Count} removed building(s) are back with their contents");
	}

	private static bool Stands(BuildingManager manager, int id)
	{
		var building = manager.FindById(id);
		if (building != null && building.IsDestroyed)
		{
			throw new InvalidOperationException($"{Describe(building)} is half removed");
		}
		return building != null;
	}

	private static void Read(BuildingManager manager, List<Piece> pieces)
	{
		using var stream = new MemoryStream();
		using (var writer = new StateBinaryWriter(stream, leaveOpen: true))
		{
			writer.WriteInt(pieces.Count);
			foreach (var piece in pieces)
			{
				writer.WriteInt(piece.AssetId);
				writer.WriteInt(piece.Id);
				writer.WriteIntArray(piece.Children);
				writer.WriteXyz(piece.Position);
				writer.WriteInt((int)piece.Rotation);
				writer.WriteBytes(piece.State);
			}
		}
		stream.Position = 0;
		using var reader = new StateBinaryReader(stream, leaveOpen: true);
		int lastId = (int)LastBuildingId.GetValue(manager);
		// чтение разбирает запись по версиям форматов открытого сохранения, а записано по нынешним
		SetSerializer.Invoke(null, new object[] { CurrentFormats() });
		try
		{
			manager.Read(reader);
		}
		finally
		{
			SetSerializer.Invoke(null, new object[] { null });
			// чтение считает последний номер заново; номера ещё не возвращённых построек занимать нельзя
			LastBuildingId.SetValue(manager, Math.Max(lastId, (int)LastBuildingId.GetValue(manager)));
		}
	}

	// без конструктора: он заводит запись всего мира, а нужны только версии
	private static SaveSerializer CurrentFormats()
	{
		var versions = new SchemaVersionCollection();
		CollectVersions.Invoke(versions, null);
		var serializer = (SaveSerializer)FormatterServices.GetUninitializedObject(typeof(SaveSerializer));
		SetVersions.Invoke(serializer, new object[] { versions });
		return serializer;
	}

	// то, что при загрузке мира читают уже не здания, а их соседи: город, места стоянок, склады
	private static void Settle(BuildingManager manager, Piece piece)
	{
		var building = manager.FindById(piece.Id);
		if (building.Parent == null && piece.ParentId != 0)
		{
			building.Parent = manager.FindById(piece.ParentId);
		}
		if (building is ConveyorConnector { StorageBuilding: null } connector && manager.FindById(piece.StorageId) is StorageNetworkBuilding storage)
		{
			storage.RegisterConnector(connector);
		}
		// город мостит землю под постройкой, только если она ещё не замощена
		Cover.SetValue(building, !piece.HadCover);
		building.City = piece.City;
		if (piece.HadCover)
		{
			building.AddCover();
		}
		else
		{
			Cover.SetValue(building, false);
		}
		BuildingExtraSync.ApplyLocation(building, piece.Extra);
		if (building is StorageNetworkBuilding node)
		{
			node.MarkSiblingsDirty();
			var siblings = node.Siblings;
			for (int i = 0; i < siblings.Count; i++)
			{
				siblings[i].Building.MarkSiblingsDirty();
			}
		}
		// пустая строка — общая постройка, null — автора не знали
		if (piece.AuthorGuid != null)
		{
			AuthorshipRegistry.SetAuthor(building, piece.AuthorGuid);
		}
	}
}
