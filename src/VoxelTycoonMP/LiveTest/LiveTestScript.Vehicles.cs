using System;
using System.Collections.Generic;
using System.Linq;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

public sealed partial class LiveTestScript
{
	private const int FleetEnginesPerType = 4;

	// покупка парка всех видов: для каждого типа транспорта с готовым маршрутом в мире —
	// тяга без прицепа, с одним и с десятью; расписание копируется у уже ездящей машины
	private bool BuyFleet(Company actor, out string reason)
	{
		reason = "ok";
		int bought = 0;
		var all = LazyManager<VehicleManager>.Current.GetAll();
		var sources = new Dictionary<VehicleType, Vehicle>();
		for (int i = 0; i < all.Count; i++)
		{
			var vehicle = all[i];
			if (vehicle != null && vehicle.IsAttached && vehicle.IsEnabled && vehicle.Schedule.GetTasks().Count > 1
				&& !sources.ContainsKey(vehicle.Type))
			{
				sources.Add(vehicle.Type, vehicle);
			}
		}
		foreach (var source in sources.Values)
		{
			bought += BuyFleetLike(source, actor);
		}
		MpLog.Info($"LIVETEST-SCRIPT: fleet bought={bought} types={sources.Count}");
		return bought > 0;
	}

	private static int BuyFleetLike(Vehicle source, Company actor)
	{
		var depots = LazyManager<BuildingManager>.Current.GetAll<VehicleDepot>().ToList()
			.Where(depot => depot.IsBuilt && depot.VehicleType == source.Type).ToList();
		var recipes = LazyManager<VehicleRecipeManager>.Current.GetAll().ToList()
			.Where(recipe => !recipe.Hidden && depots.Any(depot => depot.CanServeVehicleRecipe(recipe))).ToList();
		var engines = recipes.Where(recipe => recipe.Power > 0f).Take(FleetEnginesPerType).ToList();
		var trailers = recipes.Where(recipe => recipe.Power <= 0f).ToList();
		MpLog.Info($"LIVETEST-SCRIPT: fleet type={source.Type} depots={depots.Count} engines={engines.Count} trailers={trailers.Count}");
		int bought = 0;
		for (int e = 0; e < engines.Count; e++)
		{
			// одиночка, один и десять прицепов / вагонов
			foreach (int count in new[] { 0, 1, 10 })
			{
				var parts = new List<VehicleRecipe> { engines[e] };
				for (int t = 0; t < count && trailers.Count > 0; t++)
				{
					parts.Add(trailers[e % trailers.Count]);
				}
				if (count > 0 && trailers.Count == 0)
				{
					continue;
				}
				var depot = depots.FirstOrDefault(d => parts.All(d.CanServeVehicleRecipe));
				if (depot != null && TryLaunch(depot, parts, source, actor))
				{
					bought++;
				}
			}
		}
		return bought;
	}

	private static bool TryLaunch(VehicleDepot depot, List<VehicleRecipe> parts, Vehicle source, Company actor)
	{
		Vehicle vehicle = null;
		try
		{
			vehicle = depot.CreateVehicle();
			vehicle.Company = actor;
			foreach (var recipe in parts)
			{
				string livery = LazyManager<VehicleRecipeLiveryManager>.Current.GetSelectedLiveryName(recipe);
				livery = string.IsNullOrEmpty(livery) ? "default" : livery;
				var item = vehicle.Consist.Add(recipe, livery, null);
				if (recipe.Sections != null)
				{
					FillRecipeUnits(item, recipe, livery);
				}
			}
			// без этого состав остаётся нулевой длины: прицепы лежат один в другом
			vehicle.InvalidateUnitsCollection();
			vehicle.Schedule.CopyFrom(source.Schedule.GetTasks().ToList(), source.Schedule.TraverseOrder);
			depot.AddVehicle(vehicle, false, false);
			VehicleSync.RaiseBoughtEvent(vehicle);
			vehicle.IsEnabled = true;
			MpLog.Info($"LIVETEST-SCRIPT: fleet vehicle={vehicle.Id} type={vehicle.Type} units={vehicle.Units.Count} length={vehicle.Length:0.0}");
			return true;
		}
		catch (Exception ex)
		{
			MpLog.Info($"LIVETEST-SCRIPT: fleet buy failed: {ex.Message}");
			vehicle?.Remove();
			return false;
		}
	}

	// какие составы вообще ездят в мире прогона: тип / число секций / длина — количество
	private static string DescribeVehicles()
	{
		var counts = new SortedDictionary<string, int>();
		var all = LazyManager<VehicleManager>.Current.GetAll();
		for (int i = 0; i < all.Count; i++)
		{
			var vehicle = all[i];
			if (vehicle == null || !vehicle.IsAttached)
			{
				continue;
			}
			string key = $"{vehicle.Type}/u{vehicle.Units.Count}/L{vehicle.Length:0}";
			counts[key] = counts.TryGetValue(key, out var n) ? n + 1 : 1;
		}
		return string.Join(",", counts.Select(pair => $"{pair.Key}:{pair.Value}"));
	}
}
