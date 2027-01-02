using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Cities;
using VoxelTycoon.Tracks;

namespace SimGame;

// Мир поменьше: обрезка большого сохранения и малая новая карта. Лежит отдельно: от этого файла зависят заготовленные миры,
// и после его правки они делаются заново (stand.py)
internal static class Smaller
{
    public static void Patch(Harmony harmony)
    {
        if (Around > 0) harmony.Patch(AccessTools.DeclaredMethod(typeof(RegionManager), "UnlockRegion"), prefix: new HarmonyMethod(typeof(Smaller), nameof(FreeTheEdge)), transpiler: new HarmonyMethod(typeof(Smaller), nameof(FewerRegions)));
        _fewer |= Around > 0;
        harmony.Patch(AccessTools.DeclaredMethod(typeof(CoverManager), "SetDefaultCover"), postfix: new HarmonyMethod(typeof(Smaller), nameof(SeeAround)));
    }

    // Игра даёт землю закрытому региону, когда открывают соседний; у обрезанной карты полоса у края уже роздана
    private static void FreeTheEdge(RegionManager __instance)
    {
        var area = (Dictionary<Xz, Region>)AccessTools.Field(typeof(RegionManager), "_area").GetValue(__instance);
        foreach (var region in __instance.Regions.ToList().Where(r => r.State == RegionState.Hidden))
        {
            foreach (var xz in region.Area) area.Remove(xz);
            region.Area.Clear();
        }
    }

    // Лёгкое сохранение из большого: остаются регионы с постройками игроков и один соседний на продажу.
    // Землю за краем игра при надобности создаёт заново по зерну мира
    public static void Crop()
    {
        // лишние поезда убираем, сначала остаются едущие по маршруту: поезд из двадцати вагонов дорог в каждом кадре
        var vehicles = LazyManager<VoxelTycoon.Tracks.VehicleManager>.Current.GetAll().ToList();
        var spare = vehicles.GroupBy(v => (v.Type, v.Company)).SelectMany(kind => kind.OrderBy(v => v.Route == null || !v.IsEnabled || v.IsInDepot).ThenBy(v => v.Id).Skip(kind.Key.Type == VoxelTycoon.Tracks.VehicleType.Train ? 6 : 40)).ToList();
        foreach (var vehicle in spare)
        {
            vehicle.IsEnabled = false;
            if (vehicle.IsAttached) vehicle.Detach();
            else if (vehicle.IsInDepot) vehicle.Depot.RemoveVehicle(vehicle);
            vehicle.Remove();
        }

        var regions = Manager<RegionManager>.Current;
        var buildings = LazyManager<VoxelTycoon.Buildings.BuildingManager>.Current;
        var all = buildings.GetAll().ToList();
        var keep = new HashSet<Region>(regions.Regions.ToList().Where(r => r.State == RegionState.Unlocked));
        foreach (var building in all.Where(b => b.Company != null))
        {
            var home = regions.GetRegion((Xz)building.Position);
            if (home != null) keep.Add(home);
        }
        int built = keep.Count;
        var neighbour = regions.Regions.ToList().Where(r => r.State == RegionState.Visible && !keep.Contains(r)).OrderBy(r => keep.Min(k => Xz.SquaredDistance(k.Center, r.Center))).FirstOrDefault();
        // продаётся регион только там, где открыт один: у мира с несколькими сосед лишь занимал бы память
        if (built > 1) neighbour = null;
        if (neighbour != null) keep.Add(neighbour);
        bool Far(Xz xz) => !keep.Contains(regions.GetRegion(xz));
        // лес оставляем только рядом с постройками игроков
        var busy = new HashSet<Xz>();
        foreach (var building in all.Where(b => b.Company != null))
            for (int x = -1; x <= 1; x++)
                for (int z = -1; z <= 1; z++) busy.Add(new Xz((building.Position.X >> 4) + x, (building.Position.Z >> 4) + z));
        bool Wild(VoxelTycoon.Buildings.Building b) => b is VoxelTycoon.Buildings.Plant && !busy.Contains(new Xz(b.Position.X >> 4, b.Position.Z >> 4));

        int removed = 0;
        foreach (var building in all)
        {
            if (building.IsDestroyed || building.Parent != null || building.Company != null || !Far((Xz)building.Position) && !Wild(building)) continue;
            building.Remove(true);
            removed++;
        }
        foreach (var region in regions.Regions.ToList().Where(r => !keep.Contains(r)))
        {
            foreach (var city in region.Cities.ToList()) Manager<VoxelTycoon.Cities.CityManager>.Current.Unregister(city);
            foreach (var deposit in region.Deposits.ToList()) Manager<VoxelTycoon.Deposits.DepositManager>.Current.Unregister(deposit);
        }

        // запас вокруг: пути и станции у самой границы, камера
        var near = new HashSet<Xz>();
        foreach (var region in keep)
            foreach (var xz in region.Area)
                near.Add(new Xz(xz.X >> 5, xz.Z >> 5));
        bool Beyond(Xz xz) => !near.Contains(new Xz(xz.X >> 5, xz.Z >> 5));
        var world = Manager<WorldManager>.Current;
        Drop<Xz>(world, "_heights", Beyond);
        Drop<Xyz>(world, "_voxels", xyz => Beyond((Xz)xyz));
        Drop<Xz>(world, "_chunks", key => Beyond(key * 10));
        // цвет травы сохранён для каждой клетки большой карты и весил втрое больше самой земли
        var cover = LazyManager<CoverManager>.Current;
        Drop<Xz>(cover, "_patches", Beyond);
        ((HashSet<Xz>)AccessTools.Field(typeof(CoverManager), "_static").GetValue(cover)).RemoveWhere(xz => Beyond(xz));
        var growing = (UniqueList<Xz>)AccessTools.Field(typeof(CoverManager), "_dirty").GetValue(cover);
        // растущей траве игра 0.89 смотрит в соседей не глядя: у края она больше не растёт
        bool Edge(Xz xz) => Beyond(xz) || Beyond(new Xz(xz.X + 1, xz.Z)) || Beyond(new Xz(xz.X - 1, xz.Z)) || Beyond(new Xz(xz.X, xz.Z + 1)) || Beyond(new Xz(xz.X, xz.Z - 1));
        for (int i = growing.Count - 1; i >= 0; i--) if (Edge(growing[i])) growing.QuickRemoveAt(i);
        // у самой границы остаются закрытые соседи: город, растущий у края, спрашивает, чья там земля
        var edge = new HashSet<Region>();
        foreach (var region in regions.Regions.ToList().Where(r => !keep.Contains(r)))
        {
            region.Area.RemoveWhere(xz => Beyond(xz));
            if (region.Area.Count == 0) continue;
            edge.Add(region);
            ((System.Collections.IList)AccessTools.Field(typeof(Region), "_cities").GetValue(region)).Clear();
            ((System.Collections.IList)AccessTools.Field(typeof(Region), "_deposits").GetValue(region)).Clear();
            AccessTools.Property(typeof(Region), "State").SetValue(region, RegionState.Hidden);
        }
        Drop<Xz>(regions, "_area", Beyond);
        keep.UnionWith(edge);
        foreach (string map in new[] { "_indexToRegion", "_idToRegion" })
        {
            var table = (System.Collections.IDictionary)AccessTools.Field(typeof(RegionManager), map).GetValue(regions);
            foreach (object key in table.Keys.Cast<object>().ToList()) if (!keep.Contains((Region)table[key])) table.Remove(key);
        }
        ((List<Region>)AccessTools.Field(typeof(RegionManager), "_regions").GetValue(regions)).RemoveAll(r => !keep.Contains(r));
        Console.WriteLine($"cropped: {built} regions with the players' buildings, {keep.Count - edge.Count} left, {removed} of {all.Count} buildings and {spare.Count} of {vehicles.Count} vehicles removed");
    }

    private static void Drop<TKey>(object from, string field, Func<TKey, bool> what)
    {
        var table = (System.Collections.IDictionary)AccessTools.Field(from.GetType(), field).GetValue(from);
        foreach (var key in table.Keys.Cast<TKey>().Where(what).ToList()) table.Remove(key);
    }

    // Маленький мир: вокруг открытого региона игра заполняет на круг меньше соседей (2) или ни одного (1). Мир меньше, правила те же
    public static int Around;
    private static bool _fewer;

    private static IEnumerable<CodeInstruction> FewerRegions(IEnumerable<CodeInstruction> code)
    {
        int changed = 0;
        foreach (var step in code)
        {
            if (step.opcode == System.Reflection.Emit.OpCodes.Ldc_I4_3)
            {
                (step.opcode, step.operand) = (System.Reflection.Emit.OpCodes.Ldc_I4, Around);
                changed++;
            }
            yield return step;
        }
        // сцену открывают не раз за прогон: вторая такая же правка видит уже изменённый код
        if (changed != 5 && !(_fewer && changed == 0)) throw new InvalidOperationException($"RegionManager.UnlockRegion changed: {changed} borders instead of 5");
    }

    // Цвет травы соседних клеток игра запоминает, когда рисует землю. Здесь её не рисуют,
    // а рост травы в игре 0.89 берёт соседей не глядя
    private static void SeeAround(Xyz xyz)
    {
        foreach (var (x, z) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
        {
            var cell = new Xz(xyz.X + x, xyz.Z + z);
            Seen.Invoke(LazyManager<CoverManager>.Current, new object[] { new Xyz(cell.X, Manager<WorldManager>.Current.GetHeight(cell), cell.Z) });
        }
    }

    private static readonly MethodInfo Seen = AccessTools.DeclaredMethod(typeof(CoverManager), "GetRenderColor", new[] { typeof(Xyz) });
}
