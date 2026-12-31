using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Buildings;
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
	private static readonly MethodInfo SetSerializer = AccessTools.PropertySetter(typeof(SaveSerializer), nameof(SaveSerializer.Current));

	private static readonly MethodInfo SetVersions = AccessTools.PropertySetter(typeof(SaveSerializer), nameof(SaveSerializer.SchemaVersions));

	private static readonly FieldInfo FirstCargo = AccessTools.Field(typeof(ConveyorConnection), "FirstObstacle");

	private static readonly MethodInfo RaiseBuilt = AccessTools.Method(typeof(BuildingManager), "RaiseBuildingBuiltEvent");

	private readonly List<RemovedPiece> _pieces = new();

	private readonly List<VehicleStation> _stations = new();

	private BuildingRefDto _place;

	/// <summary>Чего вернуть нельзя. Пусто — постройка вернётся полностью.</summary>
	internal readonly List<string> Losses = new();

	/// <summary>Снять ДО сноса.</summary>
	internal static RemovedBuilding Capture(Building root)
	{
		var removed = new RemovedBuilding { _place = BuildCapture.RefOf(root) };
		foreach (var building in WithDependents(root))
		{
			removed._pieces.Add(new RemovedPiece(building));
			removed.NoteLosses(building);
			if (building is VehicleStation { IsSupportedRoutedItems: true } station)
			{
				removed._stations.Add(station);
			}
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

	// Билеты указывают на саму постройку, а не на её номер: чужие станции и вагоны возвращённую не узнают.
	// Ждавшие на снесённых станциях возвращаются вместе с ними и здесь не считаются.
	private static void NoteLostTickets(List<RemovedBuilding> batch)
	{
		if (batch.All(removed => removed._stations.Count == 0))
		{
			return;
		}
		var tickets = new List<CargoGroup>();
		foreach (var building in LazyManager<BuildingManager>.Current.GetAll().ToList())
		{
			if (building is VehicleStation { VirtualWarehouse: not null } station)
			{
				station.VirtualWarehouse.GetAvailableItems(tickets);
			}
		}
		var routes = tickets.Select(group => (group.Route, group.Count)).Concat(ProductionSync.TicketsInVehicles()).Where(ticket => ticket.Route != null).ToList();
		foreach (var removed in batch)
		{
			foreach (var station in removed._stations)
			{
				int lost = routes.Where(ticket => ReferenceEquals(ticket.Route.SourceStation, station) || ReferenceEquals(ticket.Route.TargetStation, station))
					.Sum(ticket => ticket.Count);
				if (lost > 0)
				{
					removed.Losses.Add($"{lost} passenger(s) or mail on their way to or from {Describe(station)}");
				}
			}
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
		var missing = new List<RemovedPiece>();
		NoteLostTickets(batch);
		foreach (var removed in batch)
		{
			// место занято другой такой же постройкой: прежнюю не вернуть, и это потеря
			var standing = BuildCapture.FindByRef(removed._place);
			if (standing != null && standing.Id != removed._pieces[0].Id)
			{
				removed.Losses.Add($"{Describe(standing)}: another one stands in its place");
				continue;
			}
			missing.AddRange(removed._pieces.Where(piece => !Stands(manager, piece.Id)));
		}
		if (missing.Count == 0)
		{
			return;
		}
		bool suppressSend = DemolitionSync.SuppressSend;
		bool suppressRestore = CityGrowthSync.SuppressRestore;
		DemolitionSync.SuppressSend = true;
		try
		{
			// Пути пассажиров и почты игра помнит по номерам станций, а номера вернутся прежние: новый пассажир
			// получил бы путь к снесённой станции, и игра перестала бы создавать их во всём мире.
			if (batch.Any(removed => removed._stations.Count > 0))
			{
				LazyManager<CachedRoutePathfinder>.Current.InvalidateDelayedRoutes();
			}
			Read(manager, missing);
			foreach (var piece in missing)
			{
				piece.Settle(manager, batch[0].Losses);
			}
			CityGrowthSync.SuppressRestore = true;
			foreach (var piece in missing)
			{
				RaiseBuilt.Invoke(manager, new object[] { manager.FindById(piece.Id) });
			}
		}
		finally
		{
			CityGrowthSync.SuppressRestore = suppressRestore;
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

	private static void Read(BuildingManager manager, List<RemovedPiece> pieces)
	{
		using var stream = new MemoryStream();
		using (var writer = new StateBinaryWriter(stream, leaveOpen: true))
		{
			writer.WriteInt(pieces.Count);
			foreach (var piece in pieces)
			{
				piece.Write(writer);
			}
		}
		stream.Position = 0;
		using var reader = new StateBinaryReader(stream, leaveOpen: true);
		int lastId = manager.GenerateId();
		// чтение разбирает запись по версиям форматов открытого сохранения, а записано по нынешним
		var opened = SaveSerializer.Current;
		try
		{
			SwitchSerializer(CurrentFormats());
			manager.Read(reader);
		}
		finally
		{
			SwitchSerializer(opened);
			// чтение считает последний номер заново; номера ещё не возвращённых построек занимать нельзя
			while (manager.GenerateId() < lastId)
			{
			}
		}
	}

	// поверх открытого игра другое сохранение не ставит, поэтому сначала пусто
	private static void SwitchSerializer(SaveSerializer next)
	{
		SetSerializer.Invoke(null, new object[] { null });
		if (next != null)
		{
			SetSerializer.Invoke(null, new object[] { next });
		}
	}

	// без конструктора: он заводит запись всего мира, а нужны только версии
	private static SaveSerializer CurrentFormats()
	{
		// список версий игра собирает, когда его записывает
		var versions = new SchemaVersionCollection();
		using var unused = new MemoryStream();
		using (var writer = new StateBinaryWriter(unused, leaveOpen: true))
		{
			versions.Write(writer);
		}
		var serializer = (SaveSerializer)FormatterServices.GetUninitializedObject(typeof(SaveSerializer));
		SetVersions.Invoke(serializer, new object[] { versions });
		return serializer;
	}
}
