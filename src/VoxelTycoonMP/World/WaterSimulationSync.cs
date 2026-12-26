using System;
using System.Collections;
using System.Reflection;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Обновление 25.12 добавило фоновые WaterFillSimulation и LavaCoolingSimulation.
// В ваниле их таймеры и очередь текут в каждом процессе независимо; для MP хост —
// единственный, кто симулирует, а клиенты применяют полученные результаты.
internal static class WaterSimulationSync
{
	private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

	public static bool SkipClientSimulation()
	{
		var net = ModEntry.Net;
		return net != null && net.IsActive && !net.IsHost && !ModEntry.ReplayingJournal;
	}

	public static void ApplyWaterFill(WorldManager world, Xz xz, int oldHeight)
	{
		InvokeWorld(world, "FillWater", new object[] { xz, oldHeight });
	}

	public static void ApplyLavaSolidify(WorldManager world, Xyz xyz)
	{
		InvokeWorld(world, "SolidifyLava", new object[] { xyz });
	}

	public static void ApplyTunnelFlood(WorldManager world, Xyz xyz)
	{
		if (xyz.Y < -32 || xyz.Y > 31)
		{
			throw new InvalidOperationException($"tunnel flood y out of range: {xyz.Y}");
		}
		var waterFillField = typeof(WorldManager).GetField("_waterFill", AnyInstance)
			?? throw new MissingFieldException(typeof(WorldManager).FullName, "_waterFill");
		var simulation = waterFillField.GetValue(world)
			?? throw new InvalidOperationException("WorldManager._waterFill is null");
		var tunnelsField = simulation.GetType().GetField("_tunnels", AnyInstance)
			?? throw new MissingFieldException(simulation.GetType().FullName, "_tunnels");
		var tunnels = tunnelsField.GetValue(simulation) as IDictionary
			?? throw new InvalidOperationException("WaterFillSimulation._tunnels is not IDictionary");
		var key = new Xz(xyz.X, xyz.Z);
		var column = tunnels[key];
		if (column == null)
		{
			throw new InvalidOperationException($"tunnel column not found at {key}");
		}
		var columnType = column.GetType();
		var floodedField = columnType.GetField("Flooded", AnyInstance)
			?? throw new MissingFieldException(columnType.FullName, "Flooded");
		ulong before = (ulong)floodedField.GetValue(column);
		ulong bit = 1UL << (xyz.Y + 32);
		ulong after = before | bit;
		if (after == before)
		{
			return;
		}
		floodedField.SetValue(column, after);
		tunnels[key] = column;
		if (before == 0UL)
		{
			var floodedColumnsField = simulation.GetType().GetField("_floodedColumns", AnyInstance)
				?? throw new MissingFieldException(simulation.GetType().FullName, "_floodedColumns");
			floodedColumnsField.SetValue(simulation, (int)floodedColumnsField.GetValue(simulation) + 1);
		}
		InvokeWorld(world, "MarkTunnelWaterDirty", new object[] { xyz });
	}

	private static void InvokeWorld(WorldManager world, string name, object[] args)
	{
		var method = typeof(WorldManager).GetMethod(name, AnyInstance)
			?? throw new MissingMethodException(typeof(WorldManager).FullName, name);
		method.Invoke(world, args);
	}
}
