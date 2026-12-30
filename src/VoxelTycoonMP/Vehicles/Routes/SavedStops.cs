using System.Collections.Generic;
using System.IO;
using VoxelTycoon;
using VoxelTycoon.Serialization;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Сохранение, где маршрут ведёт к станции, которой нет в списке мест, игра не открывает: чтение мира обрывается на
// первой же такой машине. Такие миры записывал сам мод, пока станция забывала свои машины (RouteSync.ReplaceTasks).
// Место возвращается как у снесённой станции: мир открывается, а новая станция на этом месте примет маршрут.
internal static class SavedStops
{
	private const byte StationKind = 1;

	private const byte DepotKind = 2;

	/// <summary>Место из сохранения. destination — то, что сейчас читается: своё положение оно уже знает.</summary>
	public static VehicleDestinationLocation Get(VehicleDestinationLocationManager manager, int id, IVehicleDestination destination)
	{
		try
		{
			return manager.Get(id);
		}
		catch (KeyNotFoundException) when (SaveSerializer.Current != null && !SchemaVersion<VehicleStationLocation>.OlderThan(2))
		{
			Restore(manager, id, destination);
			return manager.Get(id);
		}
	}

	private static void Restore(VehicleDestinationLocationManager manager, int id, IVehicleDestination destination)
	{
		var position = Xyz.Floor(destination.Target);
		// игра читает сначала все машины, потом все поезда: раз поезд уже есть, остановка — его
		var type = LazyManager<VehicleManager>.Current.GetAll(VehicleType.Train).Count > 0 ? VehicleType.Train : VehicleType.Car;
		// место заводит сама игра: ей отдаётся одна запись, какую она сделала бы в сохранении
		using var stream = new MemoryStream();
		using (var writer = new StateBinaryWriter(stream, leaveOpen: true))
		{
			bool station = destination is VehicleStationDestination;
			writer.WriteInt(1);
			writer.WriteByte(station ? StationKind : DepotKind);
			writer.WriteInt(id);
			writer.WriteXyz(position);
			writer.WriteXyz(Xyz.One);
			writer.WriteString(MpStrings.Get("mp_lost_stop", id));
			writer.WriteInt(0);
			writer.WriteByte((byte)type);
			if (station)
			{
				writer.WriteBool(true);
				writer.WriteBool(false);
			}
		}
		stream.Position = 0;
		using var reader = new StateBinaryReader(stream, leaveOpen: true);
		manager.Read(reader);
		MpLog.Error($"SAVE: a {type} route leads to stop {id} missing from the save — restored as demolished at {position}");
	}
}
