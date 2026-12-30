using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Идёт открытие региона: игра сама создаёт города и месторождения вокруг него и расчищает под
/// них место. Это работа генератора мира, а не действия игрока.
///
/// Город растёт сразу на месте: дорога строится, сносится и строится другой формы. Хост собирает его
/// постройки и рассылает только оставшиеся — черновиков было три четверти сообщений о дорогах. В летопись
/// их снос не пишется: сотни строк вытесняли бы всю историю партии.
///
/// У гостя расчистка не выполняется вовсе — снесённое хостом уже пришло, а на месте месторождения стоят
/// присланные хостом украшения. Принятая за снос игрока, она удаляла их у хоста.</summary>
internal static class RegionOpening
{
	/// <summary>Постройка, снесённая до конца открытия.</summary>
	internal sealed class Draft
	{
		public Xyz Position;

		public Xyz Size;

		public BuildingRefDto Reference;

		public NetMessage Message;
	}

	private sealed class State
	{
		public int Depth;

		public readonly List<Building> Built = new();

		public readonly HashSet<Building> Waiting = new();

		public readonly List<Draft> Drafts = new();
	}

	private static readonly WorldData<State> World = new();

	internal static bool Active => World.Current.Depth > 0;

	internal static void Enter()
	{
		World.Current.Depth++;
	}

	internal static void Exit()
	{
		var state = World.Current;
		state.Depth = Math.Max(0, state.Depth - 1);
		if (state.Depth == 0)
		{
			Flush();
		}
	}

	/// <summary>Хост: постройку, о которой узнали бы гости, отправить в конце открытия.</summary>
	internal static void NoteBuilt(Building building)
	{
		if (World.Current.Waiting.Add(building))
		{
			World.Current.Built.Add(building);
		}
	}

	/// <summary>Хост: снесена постройка. true — гости о ней ещё не знают, рассылать снос не нужно.</summary>
	internal static bool NoteRemoved(Building building)
	{
		var state = World.Current;
		if (!state.Waiting.Remove(building))
		{
			return false;
		}
		// растения и столбы землю под собой не ровняют
		if (building is not Plant && building is not VoxelTycoon.Electricity.Pole)
		{
			state.Drafts.Add(new Draft
			{
				Position = building.Position,
				Size = building.Size,
				Reference = BuildCapture.RefOf(building),
				Message = CityGrowthSync.MessageOf(building)
			});
		}
		return true;
	}

	/// <summary>Хост: отправить гостям итог. Звать до сообщения об открытии региона.</summary>
	internal static void Flush()
	{
		var state = World.Current;
		if (state.Built.Count == 0)
		{
			return;
		}
		var standing = state.Built.FindAll(building => state.Waiting.Contains(building) && building.IsBuilt && !building.IsDestroyed);
		int collected = state.Built.Count;
		var drafts = state.Drafts.ToArray();
		state.Built.Clear();
		state.Waiting.Clear();
		state.Drafts.Clear();
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience())
		{
			return;
		}
		var levelled = new HashSet<Xz>();
		foreach (var building in standing)
		{
			if (building is not Plant && building is not VoxelTycoon.Electricity.Pole)
			{
				AddCells(levelled, building.Position, building.Size);
			}
		}
		var needed = Array.FindAll(drafts, draft => !IsCovered(levelled, draft.Position, draft.Size));
		foreach (var draft in needed)
		{
			net.Broadcast(MpJson.Serialize(draft.Message));
			DemolitionSync.BroadcastRemoval(draft.Reference);
		}
		foreach (var building in standing)
		{
			net.Broadcast(MpJson.Serialize(CityGrowthSync.MessageOf(building)));
		}
		MpLog.Info($"REGION-OPEN: {collected} piece(s) built, {standing.Count} sent, {needed.Length} draft(s) sent for the ground under them");
	}

	/// <summary>Землю под черновиком ровняет у гостя и то, что встало на его место. Если какая-то клетка
	/// осталась пустой, черновик всё же нужен: иначе высота под ней у гостя была бы прежней.</summary>
	internal static bool IsCovered(HashSet<Xz> levelled, Xyz position, Xyz size)
	{
		for (int x = 0; x < size.X; x++)
		{
			for (int z = 0; z < size.Z; z++)
			{
				if (!levelled.Contains(new Xz(position.X + x, position.Z + z)))
				{
					return false;
				}
			}
		}
		return true;
	}

	internal static void AddCells(HashSet<Xz> levelled, Xyz position, Xyz size)
	{
		for (int x = 0; x < size.X; x++)
		{
			for (int z = 0; z < size.Z; z++)
			{
				levelled.Add(new Xz(position.X + x, position.Z + z));
			}
		}
	}
}
