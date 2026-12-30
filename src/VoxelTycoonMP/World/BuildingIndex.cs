using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Постройки мира по активу и клетке. Поиск по ссылке из сети раньше обходил весь мир: десятки
/// тысяч построек на каждое сообщение, а отсутствие находилось только в конце обхода.
///
/// Ведётся по событиям игры о постройке и сносе, на которые подписывается сам и сразу, как собран: повтор
/// журнала после краха идёт до общих подписок мода, а без событий три постройки и три сноса оставляют
/// число прежним. Сейв читается без событий, поэтому число построек сверяется с игрой при каждом поиске, и при расхождении указатель собирается заново. Пока собрать его
/// нельзя, ищет прежний обход. Ключи — из мира, а не из сети: подобрать их под один хеш гость не может.</summary>
internal static class BuildingIndex
{
	private sealed class State
	{
		public readonly Dictionary<BuildRefKey, Building[]> Cells = new();

		public BuildingManager Manager;

		public int Count;

		public int? CollectedAt;

		public int Lookups;
	}

	private static readonly WorldData<State> World = new();

	/// <summary>Все постройки этого актива в этой клетке. false — указателя сейчас нет, искать обходом.</summary>
	internal static bool TryGet(BuildRefKey key, out Building[] standing)
	{
		standing = Array.Empty<Building>();
		var state = World.Current;
		var manager = LazyManager<BuildingManager>.Current;
		if ((!ReferenceEquals(state.Manager, manager) || state.Count != manager.GetAll().Count) && !Rebuild(state, manager))
		{
			return false;
		}
		if (state.Cells.TryGetValue(key, out var found))
		{
			standing = found;
		}
		return true;
	}

	/// <summary>Все постройки того же актива с тем же углом. По клеткам мира их не найти: поворот рельса
	/// свою угловую клетку не занимает.</summary>
	internal static IReadOnlyList<Building> SameAnchor(Building building)
	{
		if (TryGet(BuildRefKey.Of(building), out var standing))
		{
			return standing;
		}
		var same = new List<Building>();
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < buildings.Count; i++)
		{
			if (buildings[i] != null && buildings[i].AssetId == building.AssetId && buildings[i].Position == building.Position)
			{
				same.Add(buildings[i]);
			}
		}
		return same;
	}

	private static void Add(Building building)
	{
		var state = World.Current;
		if (state.Manager != null && AddTo(state.Cells, building))
		{
			state.Count++;
		}
	}

	private static void Remove(Building building)
	{
		var state = World.Current;
		if (state.Manager != null && RemoveFrom(state.Cells, building))
		{
			state.Count--;
		}
	}

	/// <summary>На стенде с обходом мира сверяется каждый восьмой поиск, а при повторе журнала — каждый.</summary>
	internal static bool ShouldVerify()
	{
		return LiveTest.Active && ((++World.Current.Lookups & 7) == 0 || ModEntry.ReplayingJournal);
	}

	// Не чаще раза в 20 мс: посреди постройки счёт игры уже новый, а события ещё не было
	private static bool Rebuild(State state, BuildingManager manager)
	{
		int now = Environment.TickCount;
		if (state.CollectedAt != null && unchecked(now - state.CollectedAt.Value) < 20)
		{
			return false;
		}
		state.CollectedAt = now;
		state.Cells.Clear();
		var buildings = manager.GetAll();
		for (int i = 0; i < buildings.Count; i++)
		{
			if (buildings[i] != null)
			{
				AddTo(state.Cells, buildings[i]);
			}
		}
		Follow(manager);
		state.Manager = manager;
		state.Count = buildings.Count;
		MpLog.Dbg($"BUILD-INDEX: collected {state.Count} building(s)");
		return true;
	}

	private static void Follow(BuildingManager manager)
	{
		manager.BuildingBuilt -= Add;
		manager.BuildingRemoved -= Remove;
		manager.BuildingBuilt += Add;
		manager.BuildingRemoved += Remove;
	}

	internal static bool AddTo(Dictionary<BuildRefKey, Building[]> cells, Building building)
	{
		var key = BuildRefKey.Of(building);
		if (!cells.TryGetValue(key, out var standing))
		{
			cells[key] = new[] { building };
			return true;
		}
		if (IndexOf(standing, building) >= 0)
		{
			return false;
		}
		Array.Resize(ref standing, standing.Length + 1);
		standing[standing.Length - 1] = building;
		cells[key] = standing;
		return true;
	}

	internal static bool RemoveFrom(Dictionary<BuildRefKey, Building[]> cells, Building building)
	{
		var key = BuildRefKey.Of(building);
		if (!cells.TryGetValue(key, out var standing) || IndexOf(standing, building) < 0)
		{
			return false;
		}
		if (standing.Length == 1)
		{
			cells.Remove(key);
			return true;
		}
		cells[key] = Array.FindAll(standing, other => !ReferenceEquals(other, building));
		return true;
	}

	// по ссылке: у снесённой постройки сравнение Unity уже отвечает «нет такой»
	private static int IndexOf(Building[] standing, Building building)
	{
		return Array.FindIndex(standing, other => ReferenceEquals(other, building));
	}
}
