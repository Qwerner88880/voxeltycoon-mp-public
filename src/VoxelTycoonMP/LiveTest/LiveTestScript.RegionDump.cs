using System.Collections.Generic;
using System.Text;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Содержимое регионов, появившихся на карте за прогон (города создаются в соседях купленного): высоты по клеткам и постройки городов. Гостю город приходит
// без черновиков, и земля под снесённым на хосте могла бы у него остаться прежней. Стороны сравнивает
// tools/livetest/region_diff.py. Только тестовая сборка.
public sealed partial class LiveTestScript
{
	// номер региона -> сколько переписей он уже на карте; регионы сейва получают MaxValue
	private Dictionary<int, int> _openedRegions;

	private void DumpOpenedRegions()
	{
		bool first = _openedRegions == null;
		_openedRegions ??= new Dictionary<int, int>();
		var regions = Manager<RegionManager>.Current.Regions;
		for (int i = 0; i < regions.Count; i++)
		{
			var region = regions[i];
			if (region.State == RegionState.Hidden)
			{
				continue;
			}
			if (first)
			{
				_openedRegions[region.Id] = int.MaxValue;
				continue;
			}
			_openedRegions.TryGetValue(region.Id, out int seen);
			if (seen == int.MaxValue)
			{
				continue;
			}
			_openedRegions[region.Id] = seen + 1;
			// вторая перепись: у гостя к этому времени разобрано всё, что прислал хост
			if (seen == 1)
			{
				DumpRegion(region);
				_openedRegions[region.Id] = int.MaxValue;
			}
		}
	}

	private static void DumpRegion(Region region)
	{
		var area = new HashSet<Xz>();
		var columns = new SortedDictionary<int, List<Xz>>();
		foreach (var xz in region.Area)
		{
			area.Add(xz);
			if (!columns.TryGetValue(xz.X, out var column))
			{
				columns[xz.X] = column = new List<Xz>();
			}
			column.Add(xz);
		}
		var world = Manager<WorldManager>.Current;
		foreach (var pair in columns)
		{
			pair.Value.Sort((a, b) => a.Z.CompareTo(b.Z));
			var line = new StringBuilder();
			foreach (var xz in pair.Value)
			{
				line.Append((char)('0' + world.GetGroundHeight(xz) + 32));
			}
			MpLog.Info($"LIVETEST-REGION id={region.Id} x={pair.Key} heights={line}");
		}
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		int plants = 0;
		for (int i = 0; i < buildings.Count; i++)
		{
			var building = buildings[i];
			if (building == null || !building.IsBuilt || !area.Contains((Xz)building.Position))
			{
				continue;
			}
			if (building is Plant || building is Decoration)
			{
				plants++;
				continue;
			}
			MpLog.Info($"LIVETEST-REGION id={region.Id} piece={building.AssetId}@{building.Position.X},{building.Position.Y},"
				+ $"{building.Position.Z}r{(int)building.Rotation}c{(building.City != null ? 1 : 0)}");
		}
		MpLog.Info($"LIVETEST-REGION id={region.Id} plants={plants} cells={area.Count} done");
	}
}
