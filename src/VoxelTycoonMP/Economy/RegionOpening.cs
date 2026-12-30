using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Идёт открытие региона: игра сама создаёт города и месторождения вокруг него и расчищает под
/// них место. Это работа генератора мира, а не действия игрока.
///
/// Хост рассылает её итог гостям, но в летопись не пишет: сотни строк вытесняли бы всю историю партии.
/// У гостя расчистка не выполняется вовсе — снесённое хостом уже пришло, а на месте месторождения стоят
/// присланные хостом украшения. Принятая за снос игрока, она удаляла их у хоста.</summary>
internal static class RegionOpening
{
	private sealed class State
	{
		public int Depth;
	}

	private static readonly WorldData<State> World = new();

	internal static bool Active => World.Current.Depth > 0;

	internal static void Enter()
	{
		World.Current.Depth++;
	}

	internal static void Exit()
	{
		World.Current.Depth = System.Math.Max(0, World.Current.Depth - 1);
	}
}
