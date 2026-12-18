using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Индекс зданий мира по видам (станции, депо, устройства…), чтобы синхронизации не обходили все здания каждый тик.
public static class BuildingRegistry
{
	private static readonly object Gate = new();

	private static readonly List<Building> _all = new();

	// Индекс членства _all для O(1)-проверки в OnBuilt: List.Contains даёт O(N) на каждое
	// событие постройки, а при массовом появлении зданий (применение чужого мира) — O(N²).
	// Building не переопределяет Equals/GetHashCode, так что компаратор — по ссылкам,
	// ровно как у List.Contains. Порядок для потребителей даёт _all, множество — только проверки.
	private static readonly HashSet<Building> _allSet = new();

	private static readonly List<Rail> _rails = new();

	private static readonly List<Building> _production = new();

	private static BuildingManager _hookedManager;

	// Три свойства ниже — ЖИВОЙ вид списков, а не снапшот: ImmutableList<T> игры — struct
	// над тем же IList<T> без копии (тот же конвеншн у BuildingManager.GetAll и остальных
	// игровых менеджеров). Гонок нет потому, что и писатели (OnBuilt/OnRemoved/Rebuild по
	// событиям менеджера), и читатели-тики (SignalSync/ProductionSync/StatsSync) выполняются
	// в главном потоке; Gate сериализует только писателей и носит защитный характер,
	// читатели замок не берут. Внутри прохода нельзя строить/сносить мир — индексная
	// итерация по живому списку пропустит сместившиеся элементы; нужен стабильный срез —
	// ToArray()/ToList() до мутации.
	public static ImmutableList<Building> All => new ImmutableList<Building>(_all);

	public static ImmutableList<Rail> Rails => new ImmutableList<Rail>(_rails);

	public static ImmutableList<Building> Production => new ImmutableList<Building>(_production);

	public static void Initialize()
	{
		// BuildingManager — LazyManager без DontDestroyOnLoad: пересоздаётся на каждой
		// загрузке сцены. Раньше подписка делалась один раз за процесс (_initialized), и
		// со второго мира (загрузка из игрового меню, переподключение с новым миром)
		// реестр не видел ни построек, ни сносов после Rebuild()
		var manager = LazyManager<BuildingManager>.Current;
		if (ReferenceEquals(manager, _hookedManager))
		{
			return;
		}
		try
		{
			if (_hookedManager != null)
			{
				_hookedManager.BuildingBuilt -= OnBuilt;
				_hookedManager.BuildingRemoved -= OnRemoved;
			}
			manager.BuildingBuilt += OnBuilt;
			manager.BuildingRemoved += OnRemoved;
			_hookedManager = manager;
		}
		catch (Exception ex)
		{
			MpLog.Error($"BuildingRegistry.Initialize: {ex.Message}");
		}
	}

	// здания загруженного сейва появляются без события BuildingBuilt, а при инициализации их ещё нет,
	// поэтому OnGameStarted перестраивает индекс повторно
	public static void Rebuild()
	{
		lock (Gate)
		{
			_all.Clear();
			_allSet.Clear();
			_rails.Clear();
			_production.Clear();
			var buildings = LazyManager<BuildingManager>.Current.GetAll();
			for (int i = 0; i < buildings.Count; i++)
			{
				var building = buildings[i];
				if (building != null && building.IsBuilt)
				{
					_all.Add(building);
					_allSet.Add(building);
					Classify(building);
				}
			}
		}
		MpLog.Info($"BuildingRegistry: rebuilt {_all.Count} buildings");
	}

	private static void OnBuilt(Building building)
	{
		if (building == null || !building.IsBuilt)
		{
			return;
		}
		lock (Gate)
		{
			if (!_allSet.Contains(building))
			{
				_all.Add(building);
				_allSet.Add(building);
				Classify(building);
			}
		}
	}

	private static void OnRemoved(Building building)
	{
		if (building == null)
		{
			return;
		}
		lock (Gate)
		{
			_all.Remove(building);
			_allSet.Remove(building);
			var rail = building as Rail;
			if (rail != null)
			{
				_rails.Remove(rail);
			}
			_production.Remove(building);
		}
	}

	private static void Classify(Building b)
	{
		var rail = b as Rail;
		if (rail != null)
		{
			_rails.Add(rail);
		}
		else if (b is Device or Mine or StorageNetworkBuilding or ConveyorOperator)
		{
			_production.Add(b);
		}
	}
}
