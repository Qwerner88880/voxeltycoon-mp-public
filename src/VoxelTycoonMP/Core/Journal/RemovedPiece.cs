using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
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

/// <summary>Одно здание, путь или погрузчик из снесённой постройки: запись игры и то, что хранят его соседи.</summary>
internal sealed class RemovedPiece
{
	private static readonly MethodInfo WriteState = AccessTools.Method(typeof(Building), "Write");

	private readonly int _assetId;

	private readonly int[] _children;

	private readonly int _parentId;

	private readonly Xyz _position;

	private readonly BuildingRotation _rotation;

	private readonly byte[] _state;

	private readonly City _city;

	private readonly string _authorGuid;

	private readonly BuildingExtraDto _extra;

	// место в маршрутах машин
	private readonly VehicleDestinationLocation _place;

	// погрузчик, снесённый раньше своего склада: склад его в списке уже не держит
	private readonly int _storageId;

	// опоры, к которым шли провода
	private readonly int[] _wiredTo;

	internal readonly int Id;

	internal RemovedPiece(Building building)
	{
		Id = building.Id;
		_assetId = building.AssetId;
		_children = Enumerable.Range(0, building.ChildrenCount).Select(index => building.GetChild(index).Id).ToArray();
		_parentId = building.Parent != null ? building.Parent.Id : 0;
		_position = building.Position;
		_rotation = building.Rotation;
		_city = building.City;
		_authorGuid = AuthorshipRegistry.AuthorOf(building);
		_extra = building is VehicleStation or VehicleDepot ? BuildingExtraSync.Capture(building) : null;
		_place = building is VehicleStation station ? station.Location : (building as VehicleDepot)?.Location;
		_storageId = building is ConveyorConnector { StorageBuilding: not null } connector ? connector.StorageBuilding.Id : 0;
		_wiredTo = building is Pole pole ? pole._wires.Select(wire => wire.GetOtherPole(pole).Id).ToArray() : Array.Empty<int>();
		using var stream = new MemoryStream();
		using (var writer = new StateBinaryWriter(stream, leaveOpen: true))
		{
			WriteState.Invoke(building, new object[] { writer });
		}
		_state = stream.ToArray();
	}

	/// <summary>Запись в том порядке, в каком её читает BuildingManager.Read.</summary>
	internal void Write(StateBinaryWriter writer)
	{
		writer.WriteInt(_assetId);
		writer.WriteInt(Id);
		writer.WriteIntArray(_children);
		writer.WriteXyz(_position);
		writer.WriteInt((int)_rotation);
		writer.WriteBytes(_state);
	}

	/// <summary>То, что при загрузке мира читают уже не здания, а их соседи: город, места стоянок, склады.</summary>
	internal void Settle(BuildingManager manager, List<string> losses)
	{
		var building = manager.FindById(Id);
		if (building.Parent == null && _parentId != 0)
		{
			building.Parent = manager.FindById(_parentId);
		}
		if (building is ConveyorConnector { StorageBuilding: null } connector && manager.FindById(_storageId) is StorageNetworkBuilding storage)
		{
			storage.RegisterConnector(connector);
		}
		// город мостит землю под своей постройкой сам, но только если не считает её замощённой
		building.RemoveCover();
		building.City = _city;
		// игра удаляет снесённое только в конце кадра, а до того место считает занятым:
		// возвращённая станция завела бы второе, и маршруты остались бы на мёртвом
		if (_place != null && _place.Building != null && _place.Building.IsDestroyed)
		{
			UnityEngine.Object.DestroyImmediate(_place.Building.gameObject);
		}
		BuildingExtraSync.ApplyLocation(building, _extra);
		if (building is StorageNetworkBuilding node)
		{
			node.MarkSiblingsDirty();
			var siblings = node.Siblings;
			for (int i = 0; i < siblings.Count; i++)
			{
				siblings[i].Building.MarkSiblingsDirty();
			}
		}
		if (building is Pole pole)
		{
			Wire(manager, pole, losses);
		}
		// пустая строка — общая постройка, null — автора не знали
		if (_authorGuid != null)
		{
			AuthorshipRegistry.SetAuthor(building, _authorGuid);
		}
	}
	// провода игра в сохранение не пишет, а землю вокруг опоры отмечает только при постройке
	private void Wire(BuildingManager manager, Pole pole, List<string> losses)
	{
		using (var area = Area.Square(pole.Origin, pole.PoweringRadius))
		{
			foreach (Xz cell in area)
			{
				LazyManager<ElectricityManager>.Current.Mark(cell, pole);
			}
		}
		foreach (int id in _wiredTo)
		{
			if (manager.FindById(id) is Pole other)
			{
				WireSync.Connect(pole, other);
			}
			else
			{
				// снесённые раньше возвращаются позже и сами тянут провод к стоящим, поэтому пропасть
				// может только провод к опоре, которой в мире нет
				losses.Add($"wire of {RemovedBuilding.Describe(pole)} to pole {id}");
			}
		}
	}
}
