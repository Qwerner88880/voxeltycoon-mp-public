using System;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Tools;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Live-проверка новых механик 0.90: копание в прогулке (Terraform -> FlattenHeight)
// и динамит (TNT.Explode). Только тестовая сборка: действия не входят в production.
public sealed partial class LiveTestScript
{
	private const int TerrainDigestRadius = 12;

	private const int TntTestRadius = 8;

	private static bool PayForLand(double price, Vector3 position)
	{
#if GAME_089
		// подсказку с ценой в 0.89 отключить нельзя
		return ToolHelper.Execute(true, price, BudgetItem.Buildings, position, null, null);
#else
		return ToolHelper.Execute(true, price, BudgetItem.Buildings, position, null, null, false);
#endif
	}

	private static bool TryFindTerrainCell(out Xz cell, out int ground)
	{
		var world = Manager<WorldManager>.Current;
		var regions = Manager<RegionManager>.Current;
		cell = default;
		ground = 0;
		if (world == null || regions == null)
		{
			return false;
		}
		Xz origin = FindSearchOrigin(regions);
		for (int ring = 1; ring <= 80; ring++)
		{
			for (int dx = -ring; dx <= ring; dx++)
			{
				for (int dz = -ring; dz <= ring; dz++)
				{
					if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != ring)
					{
						continue;
					}
					var xz = new Xz(origin.X + dx, origin.Z + dz);
					if (!regions.IsUnlocked(xz))
					{
						continue;
					}
					int h = world.GetGroundHeight(xz);
					if (h < -20 || h > 28)
					{
						continue;
					}
					if (world.GetVoxel(new Xyz(xz.X, h, xz.Z)).IsLiquid)
					{
						continue;
					}
					if (!CanBuildHelper.CanBuild(new Xyz(xz.X, h + 1, xz.Z), new Xyz(1, 1, 1)))
					{
						continue;
					}
					cell = xz;
					ground = h;
					return true;
				}
			}
		}
		return false;
	}

	// Повторяет ровно путь FreeCameraWalkController.Terraform: цена -> FlattenHeight ->
	// ToolHelper.Execute только при локально применённом FlattenHeight. Гость получает
	// false от патча (интент), поэтому Execute у него не вызывается; считает и платит хост.
	private bool RunWalkTerraform(Company actor, bool guest, out string reason)
	{
		var world = Manager<WorldManager>.Current;
		if (!TryFindTerrainCell(out Xz xz, out int ground))
		{
			reason = "terrain_cell_not_found";
			_actionTarget = null;
			return false;
		}
		int targetY = ground - 1;
		double price = ToolHelper.GetFlattenPrice(new Xyz(xz.X, ground, xz.Z), targetY);
		_actionTarget = $"terrain:{xz.X},{xz.Z}";
		double before = actor != null ? actor.Money : 0.0;
		bool hasMoney = Company.Current != null && Company.Current.HasEnoughMoney(price);
		bool applied = hasMoney && world.FlattenHeight(new Xyz(xz.X, targetY, xz.Z), true, false);
		bool paid = applied && PayForLand(price, new Vector3(xz.X + 0.5f, targetY + 0.5f, xz.Z + 0.5f));
		int after = world.GetGroundHeight(xz);
		double afterMoney = actor != null ? actor.Money : 0.0;
		MpLog.Info($"LIVETEST-TERRAFORM t={_gameAtSeconds:0} role={LiveTest.Role} x={xz.X} z={xz.Z} from={ground} "
			+ $"target={targetY} after={after} price={price:F2} applied={(applied ? 1 : 0)} paid={(paid ? 1 : 0)} "
			+ $"moneyBefore={before:F2} moneyAfter={afterMoney:F2}");
		if (guest)
		{
			if (applied)
			{
				reason = "guest_changed_locally";
				return false;
			}
			reason = "sent";
			return true;
		}
		if (after != targetY)
		{
			reason = "height_not_changed";
			return false;
		}
		reason = "ok";
		return true;
	}

	private bool RunTnt(ScriptAction action, Company actor, bool guest, out string reason)
	{
		if (!TryFindTerrainCell(out Xz xz, out int ground))
		{
			reason = "terrain_cell_not_found";
			_actionTarget = null;
			return false;
		}
		_actionTarget = $"terrain:{xz.X},{xz.Z}";
		MpLog.Info($"LIVETEST-TNT t={_gameAtSeconds:0} role={LiveTest.Role} x={xz.X} y={ground} z={xz.Z} "
			+ $"radius={TntTestRadius} guest={(guest ? 1 : 0)}");
		LazyManager<TNT>.Current.Explode(new Xyz(xz.X, ground, xz.Z), TntTestRadius, true);
		reason = guest ? "sent" : "ok";
		return true;
	}

	// Диагностическое действие: выполняется только назначенной стороной (role=), не является
	// намерением и только читает рельеф/цвет и деньги. Параметр step= связывает гостевой замер
	// с хостовым в сценарии; суд сравнивает все три хэша и одно списание за terraform.
	private void RunTerrainProbeMirror(ScriptAction action, float elapsed)
	{
		bool ok = TryFindTerrainCell(out Xz xz, out int ground);
		string reason = ok ? "ok" : "terrain_cell_not_found";
		if (ok)
		{
			var world = Manager<WorldManager>.Current;
			_actionTarget = $"terrain:{xz.X},{xz.Z}";
			ReadTerrainDigests(xz, out uint groundHash, out uint surfaceHash, out uint colorHash);
			double money = Company.Current != null ? Company.Current.Money : 0.0;
			MpLog.Info($"LIVETEST-TERRAIN t={elapsed:0} role={LiveTest.Role} x={xz.X} z={xz.Z} "
				+ $"ground={world.GetGroundHeight(xz)} surface={world.GetHeight(xz)} "
				+ $"groundHash={groundHash:x8} surfaceHash={surfaceHash:x8} colorHash={colorHash:x8} money={money:F2}");
		}
		string line = $"LIVETEST-ACTION t={elapsed:0} id={action.Index} kind=terrain_probe role={LiveTest.Role} "
			+ $"target={_actionTarget ?? "?"} ok={(ok ? 1 : 0)} reason={reason}";
		MpLog.Info(line);
		_ownActionLines.Add(line);
		Snapshot(elapsed, action.Index.ToString(), _actionTarget);
	}

	private static void ReadTerrainDigests(Xz center, out uint groundHash, out uint surfaceHash, out uint colorHash)
	{
		var world = Manager<WorldManager>.Current;
		groundHash = 2166136261u;
		surfaceHash = 2166136261u;
		colorHash = 2166136261u;
		for (int x = center.X - TerrainDigestRadius; x <= center.X + TerrainDigestRadius; x++)
		{
			for (int z = center.Z - TerrainDigestRadius; z <= center.Z + TerrainDigestRadius; z++)
			{
				var xz = new Xz(x, z);
				int ground = world.GetGroundHeight(xz);
				int surface = world.GetHeight(xz);
				groundHash = Mix(groundHash, ground);
				surfaceHash = Mix(surfaceHash, surface);
				Color32 color = world.GetVoxel(new Xyz(x, ground, z)).Color;
				colorHash = Mix(colorHash, color.r | color.g << 8 | color.b << 16 | color.a << 24);
			}
		}
	}

	private static uint Mix(uint hash, int value)
	{
		return unchecked((hash ^ (uint)value) * 16777619u);
	}
}
