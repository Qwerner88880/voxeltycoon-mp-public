using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Пространственный индекс построек по клеткам 16×16: OwnershipPolicy.
/// ForeignBuildingCovers раньше линейно сканировал ВСЕ здания мира на каждую
/// проверяемую клетку (терраформ-интент — клетка за клеткой, опоры мостов) —
/// O(N) на клетку. Индекс перестраивается по событиям застройки менеджера и
/// отдаёт только кандидатов, чей AABB покрывает клетку.
/// Конвенция покрытия та же, что была в живом коде: AABB Position+Size (без
/// поворота).</summary>
internal static class BuildingSpatialIndex
{
	private const int CellShift = 4;

	private static readonly object Gate = new();

	private static readonly Dictionary<long, List<Building>> _cells = new();

	private static BuildingManager _hookedManager;

	private static void Invalidate()
	{
		lock (Gate)
		{
			_cells.Clear();
		}
	}

	/// <summary>Живые постройки, чей AABB может покрывать клетку (x,z); null — кандидатов нет.</summary>
	public static List<Building> Query(int x, int z)
	{
		lock (Gate)
		{
			var buildingManager = LazyManager<BuildingManager>.Current;
			if (!ReferenceEquals(buildingManager, _hookedManager))
			{
				HookLocked(buildingManager);
			}
			if (_cells.Count == 0)
			{
				RebuildLocked();
			}
			return _cells.TryGetValue(Key(x >> CellShift, z >> CellShift), out var cell) ? cell : null;
		}
	}

	private static long Key(int cx, int cz)
	{
		return ((long)(uint)cx << 32) | (uint)cz;
	}

	private static void HookLocked(BuildingManager manager)
	{
		if (_hookedManager != null)
		{
			try
			{
				_hookedManager.BuildingBuilt -= OnBuildingChanged;
				_hookedManager.BuildingRemoved -= OnBuildingChanged;
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"BuildingSpatialIndex unhook: {ex.Message}");
			}
		}
		_hookedManager = manager;
		_cells.Clear();
		if (manager != null)
		{
			manager.BuildingBuilt += OnBuildingChanged;
			manager.BuildingRemoved += OnBuildingChanged;
		}
	}

	private static void OnBuildingChanged(Building building)
	{
		Invalidate();
	}

	private static void RebuildLocked()
	{
		_cells.Clear();
		try
		{
			var buildingManager = LazyManager<BuildingManager>.Current;
			if (buildingManager == null)
			{
				return;
			}
			var buildings = buildingManager.GetAll();
			for (int i = 0; i < buildings.Count; i++)
			{
				var building = buildings[i];
				if (building == null || !building.IsBuilt)
				{
					continue;
				}
				AddBuilding(building);
			}
		}
		catch (Exception)
		{
			// частичный индекс нельзя оставлять: Query считает непустой _cells
			// валидным и не перестроит его, а без выпавшего здания проверки
			// владения молча ответят «чужих нет». Чистим и перебрасываем —
			// исключение уйдёт в вызывающего (ForeignBuildingCovers отвечает
			// fail-closed), тот же контракт, что у подписки в HookLocked
			_cells.Clear();
			throw;
		}
	}

	private static void AddBuilding(Building building)
	{
		var position = building.Position;
		var size = building.Size;
		int minX = position.X >> CellShift;
		int maxX = (position.X + Math.Max(1, size.X) - 1) >> CellShift;
		int minZ = position.Z >> CellShift;
		int maxZ = (position.Z + Math.Max(1, size.Z) - 1) >> CellShift;
		for (int cx = minX; cx <= maxX; cx++)
		{
			for (int cz = minZ; cz <= maxZ; cz++)
			{
				long key = Key(cx, cz);
				if (!_cells.TryGetValue(key, out var cell))
				{
					cell = new List<Building>(4);
					_cells[key] = cell;
				}
				cell.Add(building);
			}
		}
	}
}
