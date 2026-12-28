using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Cities;
using VoxelTycoon.Researches;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;
// Статистика, клиент: запись бюджетов, спроса городов и счётчиков в объекты игры.
public static partial class StatsSync
{
	public static void Apply(string json)
	{
		try
		{
			var stats = MpJson.Deserialize<StatsSyncDto>(json);
			if (stats == null)
			{
				return;
			}
			MultiplayerState.RunOnMainThread(() =>
			{
				try
				{
					ApplyBudgets(stats.Budgets);
					ApplyCityDemands(stats.CityDemands);
					ApplyProductionCounters(stats.ProductionCounters);
					ApplyCityCounters(stats.CityCounters);
				}
				catch (Exception applyError)
				{
					MpLog.Error($"StatsSync.Apply(main) failed: {applyError.Message}");
				}
			});
		}
		catch (Exception ex)
		{
			MpLog.Error($"StatsSync.Apply failed: {ex.Message}");
		}
	}

	private static void ApplyBudgets(List<BudgetDto> budgets)
	{
		foreach (var budget in budgets)
		{
			try
			{
				var company = Manager<CompanyManager>.Current.Get(budget.CompanyId);
				if (company == null)
				{
					continue;
				}
				var period = budget.IsCurrent ? company.CurrentBudgetPeriod : company.PreviousBudgetPeriod;
				period.Reset();
				foreach (var pair in budget.Items)
				{
					period.Add((BudgetItem)pair.Key, pair.Value);
				}
			}
			catch (Exception ex)
			{
				// клиент: применение статистики; следующий периодический StatsSync переприменит
				MpLog.Swallowed("StatsSync.ApplyBudgets", ex);
			}
		}
	}

	private static void ApplyCityDemands(List<CityDemandDto> demands)
	{
		foreach (var demand in demands)
		{
			try
			{
				var city = CityIdMap.Find(demand.CityId);
				if ((city?.Demands) == null)
				{
					continue;
				}
				var demandItem = FindItemById(demand.ItemId);
				if (demandItem != null)
				{
					var orDefault = city.Demands.GetOrDefault(demandItem);
					if (orDefault == null)
					{
						// Спрос создан ростом города на хосте после входа гостя:
						// объекта у гостя нет (TrySpawnStore на госте отключён патчами
						// роста), и раньше дельта молча пропускалась — карточка спроса
						// отсутствовала в окне гостя навсегда (city1 20261211-163624).
						orDefault = TryCreateCityDemand(city, demandItem);
					}
					if (orDefault != null)
					{
						ApplyDemandState(orDefault, demand);
					}
				}
			}
			catch (Exception ex)
			{
				// клиент: применение статистики; следующий периодический StatsSync переприменит
				MpLog.Swallowed("StatsSync.ApplyCityDemands", ex);
			}
		}
	}

	// Создать у клиента объект спроса, которого нет (создан ростом города на хосте
	// после входа гостя): рецепт и стор — те же, что выбрала игра при спавне
	// (City.TrySpawnStore: CityDemand(city, spawnInfo, storeBuilding)). Стор ищем
	// среди магазинов города, ещё не привязанных к спросу; рецепт — по товару и
	// ассету стора. Нет пары — null: следующая дельта повторит попытку (стор мог
	// ещё не доехать до гостя).
	private static CityDemand TryCreateCityDemand(City city, Item demandItem)
	{
		try
		{
			Store orphanStore = null;
			var stores = LazyManager<BuildingManager>.Current.GetAll<Store>();
			for (int i = 0; i < stores.Count && orphanStore == null; i++)
			{
				var store = stores[i];
				if (store == null || !store.IsBuilt || store.City != city)
				{
					continue;
				}
				bool bound = false;
				for (int j = 0; j < city.Demands.Count; j++)
				{
					if (city.Demands[j].Store == store)
					{
						bound = true;
						break;
					}
				}
				if (!bound)
				{
					orphanStore = store;
				}
			}
			if (orphanStore == null)
			{
				return null;
			}
			CityStoreSpawnInfo recipe = null;
			var recipes = LazyManager<CityStoreSpawnInfoManager>.Current.GetAll();
			for (int i = 0; i < recipes.Count; i++)
			{
				if (recipes[i].Item == demandItem && recipes[i].Store.AssetId == orphanStore.AssetId)
				{
					recipe = recipes[i];
					break;
				}
			}
			if (recipe == null)
			{
				return null;
			}
			var created = new CityDemand(city, recipe, orphanStore);
			city.Demands.Add(created);
			MpLog.Info($"STATS-CITY-CREATE: city={city.Id} item={demandItem.AssetId} store={orphanStore.AssetId}@{orphanStore.Position.X},{orphanStore.Position.Y},{orphanStore.Position.Z}");
			return created;
		}
		catch (Exception ex)
		{
			MpLog.Error($"StatsSync.TryCreateCityDemand failed: {ex.Message}");
			return null;
		}
	}

	private static void ApplyDemandState(CityDemand demand, CityDemandDto dto)
	{
		try
		{
			object privateField = GetPrivateField(demand, "_supplyCounter");
			if (privateField != null)
			{
				CounterSyncHelper.WriteIntPeriodCounter(privateField, dto.SupplyCurrent,
					dto.SupplyPrevious, dto.SupplyPeriodIndex, dto.SupplyLifetime);
			}
			SetPrivateField(demand, "_level", dto.Level);
			demand.Satisfaction = dto.Satisfaction;
			SetPrivateField(demand, "_count", dto.Count);
			DiagCityApply(dto);
			SetPrivateField(demand, "_price", HeadquartersPriceBonus.StoredPrice(demand, dto.Price));
			if (dto.PriceDelta?.DoubleData != null)
			{
				object priceDeltaCounter = GetPrivateField(demand, "_priceDeltaCounter");
				if (priceDeltaCounter != null)
				{
					CounterSyncHelper.WriteDoubleCounter(priceDeltaCounter, dto.PriceDelta.DoubleData, dto.PriceDelta.LifetimeD,
						dto.PriceDelta.Day, dto.PriceDelta.Index);
				}
			}
			SetPrivatePropertySetter(demand, "LevelIncreaseValue", dto.LevelIncreaseValue);
			SetPrivatePropertySetter(demand, "LevelDecreaseValue", dto.LevelDecreaseValue);
			SetPrivateBool(demand, "IsOversupplied", dto.IsOversupplied);
			if (dto.Delivered?.IntData != null)
			{
				CounterSyncHelper.WriteIntCounter(demand.DeliveredCounter, dto.Delivered.IntData,
					dto.Delivered.Lifetime, dto.Delivered.Day, dto.Delivered.Index);
			}
			if (dto.MoneyEarned?.DoubleData != null)
			{
				CounterSyncHelper.WriteDoubleCounter(demand.MoneyEarnedCounter, dto.MoneyEarned.DoubleData, dto.MoneyEarned.LifetimeD,
					dto.MoneyEarned.Day, dto.MoneyEarned.Index);
			}
		}
		catch (Exception ex)
		{
			// клиент: применение статистики; следующий периодический StatsSync переприменит
			MpLog.Swallowed("StatsSync.ApplyDemandState", ex);
		}
	}

	private static void DiagCityApply(CityDemandDto dto)
	{
		if (LiveTest.Active)
		{
			MpLog.Info($"STATS-CITY-APPLY: city={dto.CityId} item={dto.ItemId} Count={dto.Count} Supply={dto.SupplyCurrent} utc={DateTime.UtcNow:HH:mm:ss.fff}");
		}
	}

	private static void ApplyProductionCounters(List<ProductionCounterDto> counters)
	{
		foreach (var counter in counters)
		{
			try
			{
				var building = FindBuildingById(counter.BuildingId);
				var device = building as Device;
				if (device != null)
				{
					if (counter.Kind == ProductionCounterKind.ItemsProduced && counter.Data?.IntData != null)
					{
						CounterSyncHelper.WriteIntCounter(device.ItemsProducedCounter, counter.Data.IntData, counter.Data.Lifetime,
							counter.Data.Day, counter.Data.Index);
					}
					else if (counter.Kind == ProductionCounterKind.RunningCosts && counter.Data?.DoubleData != null)
					{
						CounterSyncHelper.WriteDoubleCounter(device.RunningCostsCounter, counter.Data.DoubleData, counter.Data.LifetimeD,
							counter.Data.Day, counter.Data.Index);
					}
					continue;
				}
				var mine = building as Mine;
				if (mine != null && counter.Kind == ProductionCounterKind.ResourcesMined && counter.Data?.IntData != null)
				{
					CounterSyncHelper.WriteIntCounter(mine.ResourcesMinedCounter, counter.Data.IntData, counter.Data.Lifetime,
						counter.Data.Day, counter.Data.Index);
					continue;
				}
				var lab = building as Lab;
				if (lab != null && counter.Data != null)
				{
					if (counter.Kind == ProductionCounterKind.LabDaysCompleted && counter.Data.IntData != null)
					{
						CounterSyncHelper.WriteIntCounter(lab.DaysCompletedCounter, counter.Data.IntData, counter.Data.Lifetime,
							counter.Data.Day, counter.Data.Index);
					}
					else if (counter.Kind == ProductionCounterKind.LabItemsSpent && counter.Data.IntData != null)
					{
						CounterSyncHelper.WriteIntCounter(lab.ItemsSpentCounter, counter.Data.IntData, counter.Data.Lifetime,
							counter.Data.Day, counter.Data.Index);
					}
					else if (counter.Kind == ProductionCounterKind.LabMoneySpent && counter.Data.DoubleData != null)
					{
						CounterSyncHelper.WriteDoubleCounter(lab.MoneySpentCounter, counter.Data.DoubleData, counter.Data.LifetimeD,
							counter.Data.Day, counter.Data.Index);
					}
				}
				else
				{
					var warehouse = building as Warehouse;
					if (warehouse != null && counter.Kind == ProductionCounterKind.ItemsStored && counter.Data?.IntData != null)
					{
						CounterSyncHelper.WriteIntCounter(warehouse.ItemsStoredCounter, counter.Data.IntData, counter.Data.Lifetime,
							counter.Data.Day, counter.Data.Index);
					}
				}
			}
			catch (Exception ex)
			{
				// клиент: применение статистики; следующий периодический StatsSync переприменит
				MpLog.Swallowed("StatsSync.ApplyProductionCounters", ex);
			}
		}
	}

	private static void ApplyCityCounters(List<CityCountersDto> counters)
	{
		if (counters == null)
		{
			return;
		}
		foreach (var counter in counters)
		{
			try
			{
				var city = CityIdMap.Find(counter.CityId);
				if (city != null)
				{
					ApplyCd(city.BuildingsCounter, counter.Buildings, isInt: true);
					ApplyCd(city.BuildingsRemovedCounter, counter.BuildingsRemoved, isInt: true);
					ApplyCd(city.PopulationCounter, counter.Population, isInt: true);
					ApplyCd(city.DeliveredCounter, counter.Delivered, isInt: true);
					ApplyCd(city.MoneyEarnedCounter, counter.MoneyEarned, isInt: false);
					ApplyCd(city.PassengersGeneratedCounter, counter.PassengersGenerated, isInt: true);
					ApplyCd(city.PassengersSpawnedCounter, counter.PassengersSpawned, isInt: true);
					ApplyCd(city.PassengersDespawnedCounter, counter.PassengersDespawned, isInt: true);
					ApplyCd(city.PassengersArrivedCounter, counter.PassengersArrived, isInt: true);
					ApplyCd(city.PassengersSelfArrivedCounter, counter.PassengersSelfArrived, isInt: true);
				}
			}
			catch (Exception ex)
			{
				// клиент: применение статистики; следующий периодический StatsSync переприменит
				MpLog.Swallowed("StatsSync.ApplyCityCounters", ex);
			}
		}
	}

	private static void ApplyCd(object counter, CounterDataDto data, bool isInt)
	{
		if (data != null)
		{
			if (isInt && data.IntData != null)
			{
				CounterSyncHelper.WriteIntCounter(counter, data.IntData, data.Lifetime, data.Day, data.Index);
			}
			else if (!isInt && data.DoubleData != null)
			{
				CounterSyncHelper.WriteDoubleCounter(counter, data.DoubleData, data.LifetimeD, data.Day, data.Index);
			}
		}
	}
}
