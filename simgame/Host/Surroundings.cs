using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using HarmonyLib;
using Unity.Services.Analytics;
using VoxelTycoon;
using VoxelTycoon.AssetManagement;

namespace SimGame;

// Что у каждого прогона своё: папка модов. Папка самой игры только читается
internal static class Surroundings
{
    // Игра берёт моды из своей папки Content — там стоит мод игрока, а проверяется другой
    public static void UseMods(string folder)
    {
        var field = typeof(PackFetcher).GetFields(BindingFlags.Static | BindingFlags.NonPublic).Single(f => f.FieldType == typeof(DirectoryInfo));
        field.SetValue(null, new DirectoryInfo(folder));
    }

    // Steam и статистика издателя в прогонах выключены: первому не с чем говорить, второй нечего отправлять.
    // Загружая мир, игра снимает все правки Harmony, поэтому вызывается перед каждой сценой
    public static void Silence()
    {
        var harmony = new Harmony("simgame.silence");
        var game = typeof(VoxelTycoon.Company).Assembly;
        foreach (string name in new[] { "VoxelTycoon.Analytics.AnalyticsManager", "VoxelTycoon.Integrations.Steam.SteamManager", "VoxelTycoon.AssetManagement.SteamWorkshopHelper" })
        {
            // игра 0.89 зовёт Steam каждый кадр и на выходе, не глядя, поднялся ли он
            foreach (string step in new[] { "OnInitialize", "OnUpdate", "OnDeinitialize", "StartPlaytimeTracking", "StopPlaytimeTracking" })
            {
                var method = AccessTools.DeclaredMethod(game.GetType(name, true), step);
                if (method != null)
                {
                    harmony.Patch(method, prefix: new HarmonyMethod(typeof(Surroundings), nameof(Skip)));
                }
            }
        }
        foreach (string name in Timed)
        {
            int dot = name.LastIndexOf('.');
            foreach (var method in AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(name.Substring(0, dot))).Where(t => t != null)
                .SelectMany(t => t.GetMethods(AccessTools.all | BindingFlags.DeclaredOnly)).Where(m => m.Name == name.Substring(dot + 1) && !m.ContainsGenericParameters && m.GetMethodBody() != null).ToArray())
            {
                harmony.Patch(method, prefix: new HarmonyMethod(typeof(Surroundings), nameof(Enter)), finalizer: new HarmonyMethod(typeof(Surroundings), nameof(Exit)));
            }
        }
        if (Around > 0) harmony.Patch(AccessTools.DeclaredMethod(typeof(RegionManager), "UnlockRegion"), prefix: new HarmonyMethod(typeof(Surroundings), nameof(FreeTheEdge)), transpiler: new HarmonyMethod(typeof(Surroundings), nameof(FewerRegions)));
        _fewer |= Around > 0;
        harmony.Patch(AccessTools.DeclaredMethod(typeof(VoxelTycoon.AssetLoading.ObjImporter), "ImportFile"), prefix: new HarmonyMethod(typeof(Models), nameof(Models.Load)), postfix: new HarmonyMethod(typeof(Models), nameof(Models.Save)));
        // рисует готовый интерфейс на экран; сами окна и их раскладка от этого не зависят
        harmony.Patch(AccessTools.DeclaredMethod(typeof(VoxelTycoon.UI.UIRenderer), "Render"), prefix: new HarmonyMethod(typeof(Surroundings), nameof(Skip)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(CoverManager), "SetDefaultCover"), postfix: new HarmonyMethod(typeof(Surroundings), nameof(SeeAround)));
        // игра обращается к службе без проверок, поэтому она есть, но не включена: записи она пропускает
        var instance = AccessTools.Field(typeof(AnalyticsService), "m_Instance");
        var empty = FormatterServices.GetUninitializedObject(instance.FieldType);
        GC.SuppressFinalize(empty);
        instance.SetValue(null, empty);
    }

    private static bool Skip() => false;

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

    // какие методы игры замерить отдельно: --time Тип.Метод,Тип.Метод (вместе с --costs)
    public static string[] Timed = new string[0];

    private static void Enter() => Engine.Costs.Enter();

    private static void Exit(MethodBase __originalMethod) => Engine.Costs.Exit($"  {__originalMethod.DeclaringType?.Name}.{__originalMethod.Name}");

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
