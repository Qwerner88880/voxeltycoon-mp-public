using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Buildings;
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
	private static readonly MethodInfo SetSerializer = AccessTools.PropertySetter(typeof(SaveSerializer), nameof(SaveSerializer.Current));

	private static readonly MethodInfo SetVersions = AccessTools.PropertySetter(typeof(SaveSerializer), nameof(SaveSerializer.SchemaVersions));

	private static readonly FieldInfo FirstCargo = AccessTools.Field(typeof(ConveyorConnection), "FirstObstacle");

	private static readonly MethodInfo RaiseBuilt = AccessTools.Method(typeof(BuildingManager), "RaiseBuildingBuiltEvent");

	private readonly List<RemovedPiece> _pieces = new();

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
			removed._pieces.Add(new RemovedPiece(building));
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
		else if (building is VehicleStation { IsSupportedRoutedItems: true })
		{
			// билеты указывают на саму постройку, а не на её номер: чужие станции и вагоны возвращённую не узнают
			Losses.Add("passengers and mail on their way to or from " + Describe(building));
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
				piece.Settle(manager);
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
		SetSerializer.Invoke(null, new object[] { CurrentFormats() });
		try
		{
			manager.Read(reader);
		}
		finally
		{
			SetSerializer.Invoke(null, new object[] { null });
			// чтение считает последний номер заново; номера ещё не возвращённых построек занимать нельзя
			while (manager.GenerateId() < lastId)
			{
			}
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
