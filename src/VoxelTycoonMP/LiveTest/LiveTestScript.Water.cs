using System;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Tools;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Растекание воды 0.90 на стенде: water_dig копает сухую клетку у берега ниже уровня воды, и вода
// затекает в неё сама. Считает её только хост, гость обязан получить то же. Обе стороны раз в
// пять секунд пишут отпечаток одного и того же куска берега — сверяет их вердикт
public sealed partial class LiveTestScript
{
	private const int ShoreRadius = 12;

	private const float ShoreInterval = 5f;

	// Середина куска берега: выбирается один раз, до копания, одинаковым поиском у обеих сторон
	private Xz? _shore;

	private float _shoreDueAt;

	private void TickShore(float elapsed)
	{
		if (elapsed < _shoreDueAt)
		{
			return;
		}
		_shoreDueAt = elapsed + ShoreInterval;
		if (_shore == null)
		{
			if (!TryFindShoreCell(FindSearchOrigin(Manager<RegionManager>.Current), 1, 250, out Xyz found, out _))
			{
				MpLog.Info($"LIVETEST-WATER t={elapsed:0} role={LiveTest.Role} shore not found");
				return;
			}
			_shore = new Xz(found.X, found.Z);
		}
		var world = Manager<WorldManager>.Current;
		ReadTerrainDigests(_shore.Value, out uint groundHash, out uint surfaceHash, out uint colorHash);
		int wet = 0;
		uint wetHash = 2166136261u;
		for (int x = _shore.Value.X - ShoreRadius; x <= _shore.Value.X + ShoreRadius; x++)
		{
			for (int z = _shore.Value.Z - ShoreRadius; z <= _shore.Value.Z + ShoreRadius; z++)
			{
				int liquid = IsWater(world, new Xz(x, z), out _) ? 1 : 0;
				wet += liquid;
				wetHash = Mix(wetHash, liquid);
			}
		}
		MpLog.Info($"LIVETEST-WATER t={elapsed:0} role={LiveTest.Role} x={_shore.Value.X} z={_shore.Value.Z} wet={wet} "
			+ $"wetHash={wetHash:x8} groundHash={groundHash:x8} surfaceHash={surfaceHash:x8} colorHash={colorHash:x8}");
	}

	private bool DigWater(Company actor, bool guest, out string reason)
	{
		if (_shore == null || !TryFindShoreCell(_shore.Value, 0, ShoreRadius - 2, out Xyz cell, out int water))
		{
			reason = "shore_not_found";
			return false;
		}
		var world = Manager<WorldManager>.Current;
		int target = water - 1;
		double price = ToolHelper.GetFlattenPrice(cell, target);
		if (!actor.HasEnoughMoney(price))
		{
			reason = "not_enough_money";
			return false;
		}
		_actionTarget = $"water:{cell.X},{cell.Z}";
		bool applied = world.FlattenHeight(new Xyz(cell.X, target, cell.Z), true, false);
		if (applied)
		{
			ToolHelper.Execute(true, price, BudgetItem.Buildings, new Vector3(cell.X + 0.5f, target + 0.5f, cell.Z + 0.5f),
				null, null, false);
		}
		MpLog.Info($"LIVETEST-WATER-DIG t={_gameAtSeconds:0} role={LiveTest.Role} x={cell.X} z={cell.Z} from={cell.Y} target={target} "
			+ $"water={water} applied={(applied ? 1 : 0)}");
		if (applied == guest)
		{
			reason = guest ? "guest_changed_locally" : "height_not_changed";
			return false;
		}
		reason = guest ? "sent" : "ok";
		return true;
	}

	// Сухая свободная клетка, рядом с которой вода стоит не выше её самой: выше — уже затекла бы
	private static bool TryFindShoreCell(Xz origin, int fromRing, int toRing, out Xyz cell, out int water)
	{
		var world = Manager<WorldManager>.Current;
		var regions = Manager<RegionManager>.Current;
		for (int ring = fromRing; ring <= toRing; ring++)
		{
			for (int dx = -ring; dx <= ring; dx++)
			{
				for (int dz = -ring; dz <= ring; dz++)
				{
					var here = new Xz(origin.X + dx, origin.Z + dz);
					if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != ring || !regions.IsUnlocked(here) || IsWater(world, here, out int ground))
					{
						continue;
					}
					water = int.MinValue;
					foreach (Xz step in new[] { new Xz(1, 0), new Xz(-1, 0), new Xz(0, 1), new Xz(0, -1) })
					{
						if (IsWater(world, here + step, out int level))
						{
							water = Math.Max(water, level);
						}
					}
					if (water > WorldSettings.Current.LavaHeight + 1 && ground >= water && ground - water <= 3
						&& CanBuildHelper.CanBuild(new Xyz(here.X, ground + 1, here.Z), new Xyz(1, 1, 1)))
					{
						cell = new Xyz(here.X, ground, here.Z);
						return true;
					}
				}
			}
		}
		cell = default;
		water = 0;
		return false;
	}

	private static bool IsWater(WorldManager world, Xz xz, out int height)
	{
		height = world.GetHeight(xz);
		return world.GetVoxel(new Xyz(xz.X, height, xz.Z)).IsLiquid;
	}
}
