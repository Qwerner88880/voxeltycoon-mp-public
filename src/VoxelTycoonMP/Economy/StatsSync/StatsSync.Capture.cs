using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Cities;
using VoxelTycoon.Researches;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;
// Статистика, хост: сбор бюджетов, спроса городов и счётчиков; неизменившееся не отправляется.
public static partial class StatsSync
{
	private static void CaptureBudgets(StatsSyncDto dto)
	{
		try
		{
			// Фаза 7A: дедуп бюджетов — как у demands/counters, неизменный бюджет не
			// отправляется между базовыми линиями (60 с); ключ детерминирован (сортировка
			// по id статьи), «ноль» в Items уже не попадает (фильтр в CaptureBudget)
			var companies = Manager<CompanyManager>.Current.GetAll();
			for (int i = 0; i < companies.Count; i++)
			{
				var company = companies[i];
				CaptureBudgetWithDedup(dto, company, isCurrent: true);
				CaptureBudgetWithDedup(dto, company, isCurrent: false);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"CaptureBudgets: {ex.Message}");
		}
	}

	private static void CaptureBudgetWithDedup(StatsSyncDto dto, Company company, bool isCurrent)
	{
		var period = isCurrent ? company.CurrentBudgetPeriod : company.PreviousBudgetPeriod;
		var budget = CaptureBudget(company, period, isCurrent);
		string budgetKey = $"{company.Id}:{(isCurrent ? "c" : "p")}";
		var signature = new StringBuilder(64);
		// Сигнатура зависит только от содержимого: порядок перебора Dictionary — это
		// порядок вставки, и он не гарантирован (ListDictionary игры может
		// переупорядочить статьи), поэтому сортируем пары по id статьи, как обещано
		// в комментарии CaptureBudgets — иначе то же содержимое давало бы другую
		// сигнатуру, и неизменный бюджет переотправлялся бы без изменений
		var articles = new List<KeyValuePair<int, double>>(budget.Items);
		articles.Sort((a, b) => a.Key.CompareTo(b.Key));
		foreach (var pair in articles)
		{
			signature.Append(pair.Key).Append('=').Append(pair.Value.ToString("R", CultureInfo.InvariantCulture)).Append(';');
		}
		string budgetSignature = signature.ToString();
		if (!_bypassDedup)
		{
			if (Session.Current.LastBudgetKey.TryGetValue(budgetKey, out var lastKey) && lastKey == budgetSignature)
			{
				return;
			}
			Session.Current.LastBudgetKey[budgetKey] = budgetSignature;
		}
		dto.Budgets.Add(budget);
	}

	private static BudgetDto CaptureBudget(Company company, BudgetPeriod period, bool isCurrent)
	{
		var budget = new BudgetDto
		{
			CompanyId = company.Id,
			IsCurrent = isCurrent
		};
		try
		{
			var items = period.Items;
			for (int i = 0; i < items.Count; i++)
			{
				double amount = period.Get(items[i]);
				if (amount != 0.0)
				{
					budget.Items[(int)items[i]] = amount;
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"StatsSync.CaptureBudget failed: {ex.Message}");
		}
		return budget;
	}

	// Полная базовая линия раз в 60 с — только по городам в ОТКРЫТЫХ регионах. Города в закрытых
	// регионах не симулируются игрой (дома и магазины работают только в открытом регионе), их
	// счётчики стоят на месте, поэтому их линия идёт раз в 5 минут; реальные изменения таких
	// городов всё равно уходят обычной дельтой, а вход клиента получает полный снимок.
	private static float _lastColdBaselineAt = -999f;

	private const float ColdBaselineSeconds = 300f;

	private static bool BaselineDue()
	{
		float now = Time.unscaledTime;
		if (now - Session.Current.LastFullBaselineAt >= 60f)
		{
			Session.Current.LastFullBaselineAt = now;
			bool includeCold = now - _lastColdBaselineAt >= ColdBaselineSeconds;
			if (includeCold)
			{
				_lastColdBaselineAt = now;
			}
			Session.Current.LastBudgetKey.Clear();
			Session.Current.LastProdCounterKey.Clear();
			ClearCityKeys(Session.Current.LastDemandKey, includeCold, key =>
			{
				int colon = key.IndexOf(':');
				return colon > 0 && int.TryParse(key.Substring(0, colon), out int id) ? id : -1;
			});
			ClearCityKeys(Session.Current.LastCityCountersKey, includeCold, id => id);
			return true;
		}
		return false;
	}

	private static void ClearCityKeys<TKey>(Dictionary<TKey, string> keys, bool includeCold, Func<TKey, int> cityIdOf)
	{
		if (includeCold)
		{
			keys.Clear();
			return;
		}
		var hot = new List<TKey>();
		foreach (var key in keys.Keys)
		{
			if (IsHotCityId(cityIdOf(key)))
			{
				hot.Add(key);
			}
		}
		foreach (var key in hot)
		{
			keys.Remove(key);
		}
	}

	private static bool IsHotCityId(int cityId)
	{
		try
		{
			var city = cityId >= 0 ? Manager<CityManager>.Current.FindById(cityId) : null;
			// неизвестный город считаем «горячим»: лучше лишний раз отправить, чем потерять
			return city == null || city.Region == null || city.Region.State == RegionState.Unlocked;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("StatsSync.IsHotCityId", swallowed);
			return true;
		}
	}

	private static CityDemandDto CaptureDemandOne(City city, CityDemand demand)
	{
		try
		{
			(double[], double, int, int) priceDeltaCounter =
				CounterSyncHelper.ReadDoubleCounter(GetPrivateField(demand, "_priceDeltaCounter"));
			(long[], long, int, int) deliveredCounter = CounterSyncHelper.ReadIntCounter(demand.DeliveredCounter);
			(double[], double, int, int) earnedCounter = CounterSyncHelper.ReadDoubleCounter(demand.MoneyEarnedCounter);
			(int, int, int, int) supplyCounter = CounterSyncHelper.ReadIntPeriodCounter(GetPrivateField(demand, "_supplyCounter"));
			// Supply/Demand/Capacity в DTO не собираем: в игре это вычисляемые геттеры
			// (CityDemand.Supply = _supplyCounter.CurrentValue, Demand = GetDemand(Level),
			// Capacity = Demand * _capacityMultiplier) — клиент восстановит их из синка
			// _supplyCounter и _level, а Apply эти поля никогда не читал: был только
			// мёртвый груз в каждом demand-DTO (аудит 068-F3)
			var demandDto = new CityDemandDto
			{
				CityId = city.Id,
				ItemId = demand.Item.AssetId,
				Count = demand.Count,
				Level = demand.Level,
				Satisfaction = demand.Satisfaction,
				IsOversupplied = demand.IsOversupplied,
				// хранимая цена, а не demand.Price: та зависит от того, чья компания смотрит
				Price = HeadquartersPriceBonus.NeutralPrice(demand, (double)GetPrivateField(demand, "_price")),
				LevelIncreaseValue = demand.LevelIncreaseValue,
				LevelDecreaseValue = demand.LevelDecreaseValue,
				Delivered = ToCounterDto(deliveredCounter.Item1, null, deliveredCounter.Item2,
					0.0, deliveredCounter.Item3, deliveredCounter.Item4),
				PriceDelta = ToCounterDto(null, priceDeltaCounter.Item1, 0L,
					priceDeltaCounter.Item2, priceDeltaCounter.Item3, priceDeltaCounter.Item4),
				MoneyEarned = ToCounterDto(null, earnedCounter.Item1, 0L, earnedCounter.Item2, earnedCounter.Item3, earnedCounter.Item4)
			};
			(demandDto.SupplyCurrent, demandDto.SupplyPrevious, demandDto.SupplyPeriodIndex, demandDto.SupplyLifetime) =
				supplyCounter;
			// Единственная точка захвата живого прогона: все пути отправки спроса города пиру
			// (периодическая дельта CaptureCityDemands, полный снимок новичку и адресный снимок
			// CaptureCityDemandsOne) проходят отсюда, поэтому строка STATS-CITY-CAP отвечает
			// снимку, реально ушедшему на провод (дедуп неизменившийся не вызывает: дельта их
			// пропускает); вердикт сверяет STATS-CITY-READ гостя с последним CAP до его чтения
			if (LiveTest.Active)
			{
				MpLog.Info($"STATS-CITY-CAP: city={city.Id} item={demand.Item.AssetId} Count={demand.Count} Supply={demand.Supply} utc={DateTime.UtcNow:HH:mm:ss.fff}");
			}
			return demandDto;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("StatsSync.CaptureDemandOne", swallowed);
			return null;
		}
	}

	private static string DemandSignature(CityDemand demand)
	{
		(double[], double, int, int) priceDeltaCounter = CounterSyncHelper.ReadDoubleCounter(GetPrivateField(demand, "_priceDeltaCounter"));
		(long[], long, int, int) deliveredCounter = CounterSyncHelper.ReadIntCounter(demand.DeliveredCounter);
		(double[], double, int, int) earnedCounter = CounterSyncHelper.ReadDoubleCounter(demand.MoneyEarnedCounter);
		(int, int, int, int) supplyCounter = CounterSyncHelper.ReadIntPeriodCounter(GetPrivateField(demand, "_supplyCounter"));
		// Каждый счётчик вносит lifetime/day/index/хэш данных — ровно то, что уходит
		// в DTO. Раньше double-счётчики (earned, priceDelta) опускали Index: чистый
		// переход дня/индекса без изменения данных не менял сигнатуру, и клиент держал
		// устаревшие day/index (аудит 068-F7)
		return string.Join("/", demand.Supply.ToString(CultureInfo.InvariantCulture), demand.Demand.ToString(CultureInfo.InvariantCulture),
			demand.Count.ToString(CultureInfo.InvariantCulture), demand.Capacity.ToString(CultureInfo.InvariantCulture),
			demand.Level.ToString(CultureInfo.InvariantCulture), ((double)GetPrivateField(demand, "_price")).ToString("R", CultureInfo.InvariantCulture),
			demand.Satisfaction.ToString("R", CultureInfo.InvariantCulture), demand.IsOversupplied ? "1" : "0",
			demand.LevelIncreaseValue.ToString(CultureInfo.InvariantCulture),
			demand.LevelDecreaseValue.ToString(CultureInfo.InvariantCulture), deliveredCounter.Item2.ToString(CultureInfo.InvariantCulture),
			deliveredCounter.Item3.ToString(CultureInfo.InvariantCulture), deliveredCounter.Item4.ToString(CultureInfo.InvariantCulture),
			ArrayHash(deliveredCounter.Item1).ToString(CultureInfo.InvariantCulture),
			earnedCounter.Item2.ToString("R", CultureInfo.InvariantCulture),
			earnedCounter.Item3.ToString(CultureInfo.InvariantCulture), earnedCounter.Item4.ToString(CultureInfo.InvariantCulture),
			ArrayHash(earnedCounter.Item1).ToString(CultureInfo.InvariantCulture),
			priceDeltaCounter.Item2.ToString("R", CultureInfo.InvariantCulture),
			priceDeltaCounter.Item3.ToString(CultureInfo.InvariantCulture), priceDeltaCounter.Item4.ToString(CultureInfo.InvariantCulture),
			ArrayHash(priceDeltaCounter.Item1).ToString(CultureInfo.InvariantCulture),
			supplyCounter.Item1.ToString(CultureInfo.InvariantCulture),
			supplyCounter.Item2.ToString(CultureInfo.InvariantCulture), supplyCounter.Item3.ToString(CultureInfo.InvariantCulture),
			supplyCounter.Item4.ToString(CultureInfo.InvariantCulture));
	}

	private static void CaptureCityDemands(StatsSyncDto dto)
	{
		try
		{
			var cities = Manager<CityManager>.Current.Cities;
			for (int i = 0; i < cities.Count; i++)
			{
				var city = cities[i];
				var demands = city.Demands;
				if (demands == null)
				{
					continue;
				}
				for (int j = 0; j < demands.Count; j++)
				{
					var demand = demands[j];
					if ((demand?.Item) == null)
					{
						continue;
					}
					try
					{
						string key = $"{city.Id}:{demand.Item.AssetId}";
						string demandSignature = DemandSignature(demand);
						if (_bypassDedup || !Session.Current.LastDemandKey.TryGetValue(key, out var lastKey) || !(lastKey == demandSignature))
						{
							// сигнатуру фиксируем только после успешной сборки DTO: null от
							// CaptureDemandOne не должен глушить изменение спроса до следующей
							// смены сигнатуры или базовой линии (60 с hot / 300 с cold)
							var demandDto = CaptureDemandOne(city, demand);
							if (demandDto != null)
							{
								dto.CityDemands.Add(demandDto);
								if (!_bypassDedup)
								{
									Session.Current.LastDemandKey[key] = demandSignature;
								}
							}
							// здесь стоял второй
							// экземпляр DTO, собранный повторным чтением всех четырёх
							// счётчиков и отброшенный — чистый мусор от декомпиляции
						}
					}
					catch (Exception ex)
					{
						MpLog.Dbg($"StatsSync.CaptureCityDemands failed: {ex.Message}");
					}
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"CaptureCityDemands: {ex.Message}");
		}
	}

	private static void CaptureProductionCounters(StatsSyncDto dto)
	{
		try
		{
			// ОДИН ПРОХОД по глобальному реестру производств (верификация 
			// №10a): внешний цикл по компаниям не использовал all[i] и повторял тело
			// N раз — на каждом 10-с тике N-кратно пересчитывались рефлективные подписи,
			// а при scope-5 (bypass) DTO каждого здания попадали в снимок по числу компаний
			var production = BuildingRegistry.Production;
			for (int i = 0; i < production.Count; i++)
			{
				var building = production[i];
				// городские House/Store и конвейерные фильтры/буферы тоже числятся в реестре
				// производств (BuildingRegistry.Classify: StorageNetworkBuilding / ConveyorOperator),
				// но статистических счётчиков не имеют — пропускаем их до сигнатуры и записи
				// кэша дедупа, иначе Guid-подпись (конец ProductionSignature) не совпадала с
				// кэшем и перезаписывала его на каждом тике, ничего не эмитируя.
				// Недостроенные (IsBuilt=false) — по той же причине: кэш дедупа не должен
				// фиксироваться без эмиссии; реестр регистрирует только построенные, так что
				// это страховка от рассинхрона состояния
				if (building is not (Device or Mine or Lab or Warehouse) || !building.IsBuilt)
				{
					continue;
				}
				string key = $"P{building.Id}";
				string productionSignature = ProductionSignature(building);
				if (!_bypassDedup)
				{
					if (Session.Current.LastProdCounterKey.TryGetValue(key, out var lastKey) && lastKey == productionSignature)
					{
						continue;
					}
					Session.Current.LastProdCounterKey[key] = productionSignature;
				}
				// Типовая цепочка Device/Mine/Lab/Warehouse — единая точка правды: та же
				// сборка, что и в адресных снимках (SendFullSnapshotToPeer/SendTargeted);
				// второй экземпляр тела обязан был бы меняться синхронно (аудит 068-F8)
				CaptureProductionCountersOne(dto, building);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"CaptureProductionCounters: {ex.Message}");
		}
	}

	private static CityCountersDto CaptureCityCountersOne(City city)
	{
		try
		{
			return new CityCountersDto
			{
				CityId = city.Id,
				Buildings = IntCd(CounterSyncHelper.ReadIntCounter(city.BuildingsCounter)),
				BuildingsRemoved = IntCd(CounterSyncHelper.ReadIntCounter(city.BuildingsRemovedCounter)),
				Population = IntCd(CounterSyncHelper.ReadIntCounter(city.PopulationCounter)),
				Delivered = IntCd(CounterSyncHelper.ReadIntCounter(city.DeliveredCounter)),
				MoneyEarned = DblCd(CounterSyncHelper.ReadDoubleCounter(city.MoneyEarnedCounter)),
				PassengersGenerated = IntCd(CounterSyncHelper.ReadIntCounter(city.PassengersGeneratedCounter)),
				PassengersSpawned = IntCd(CounterSyncHelper.ReadIntCounter(city.PassengersSpawnedCounter)),
				PassengersDespawned = IntCd(CounterSyncHelper.ReadIntCounter(city.PassengersDespawnedCounter)),
				PassengersArrived = IntCd(CounterSyncHelper.ReadIntCounter(city.PassengersArrivedCounter)),
				PassengersSelfArrived = IntCd(CounterSyncHelper.ReadIntCounter(city.PassengersSelfArrivedCounter))
			};
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"CaptureCityCountersOne: {ex.Message}");
			return null;
		}
	}

	private static void CaptureCityDemandsOne(StatsSyncDto dto, City city)
	{
		try
		{
			var demands = city.Demands;
			if (demands == null)
			{
				return;
			}
			for (int i = 0; i < demands.Count; i++)
			{
				var demand = demands[i];
				if ((demand?.Item) != null)
				{
					var demandDto = CaptureDemandOne(city, demand);
					if (demandDto != null)
					{
						dto.CityDemands.Add(demandDto);
					}
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"CaptureCityDemandsOne: {ex.Message}");
		}
	}

	private static void CaptureProductionCountersOne(StatsSyncDto dto, Building building)
	{
		try
		{
			var device = building as Device;
			if (device != null && device.IsBuilt)
			{
				(long[], long, int, int) producedCounter = CounterSyncHelper.ReadIntCounter(device.ItemsProducedCounter);
				dto.ProductionCounters.Add(new ProductionCounterDto
				{
					BuildingId = device.Id,
					Kind = ProductionCounterKind.ItemsProduced,
					Data = ToCounterDto(producedCounter.Item1, null, producedCounter.Item2,
						0.0, producedCounter.Item3, producedCounter.Item4)
				});
				(double[], double, int, int) costsCounter = CounterSyncHelper.ReadDoubleCounter(device.RunningCostsCounter);
				dto.ProductionCounters.Add(new ProductionCounterDto
				{
					BuildingId = device.Id,
					Kind = ProductionCounterKind.RunningCosts,
					Data = ToCounterDto(null, costsCounter.Item1, 0, costsCounter.Item2, costsCounter.Item3, costsCounter.Item4)
				});
				return;
			}
			var mine = building as Mine;
			if (mine != null && mine.IsBuilt)
			{
				(long[], long, int, int) minedCounter = CounterSyncHelper.ReadIntCounter(mine.ResourcesMinedCounter);
				dto.ProductionCounters.Add(new ProductionCounterDto
				{
					BuildingId = mine.Id,
					Kind = ProductionCounterKind.ResourcesMined,
					Data = ToCounterDto(minedCounter.Item1, null, minedCounter.Item2, 0.0, minedCounter.Item3, minedCounter.Item4)
				});
				return;
			}
			var lab = building as Lab;
			if (lab != null && lab.IsBuilt)
			{
				(long[], long, int, int) labDaysCounter = CounterSyncHelper.ReadIntCounter(lab.DaysCompletedCounter);
				dto.ProductionCounters.Add(new ProductionCounterDto
				{
					BuildingId = lab.Id,
					Kind = ProductionCounterKind.LabDaysCompleted,
					Data = ToCounterDto(labDaysCounter.Item1, null, labDaysCounter.Item2, 0.0, labDaysCounter.Item3, labDaysCounter.Item4)
				});
				(long[], long, int, int) labItemsCounter = CounterSyncHelper.ReadIntCounter(lab.ItemsSpentCounter);
				dto.ProductionCounters.Add(new ProductionCounterDto
				{
					BuildingId = lab.Id,
					Kind = ProductionCounterKind.LabItemsSpent,
					Data = ToCounterDto(labItemsCounter.Item1, null, labItemsCounter.Item2,
						0.0, labItemsCounter.Item3, labItemsCounter.Item4)
				});
				(double[], double, int, int) labMoneyCounter = CounterSyncHelper.ReadDoubleCounter(lab.MoneySpentCounter);
				dto.ProductionCounters.Add(new ProductionCounterDto
				{
					BuildingId = lab.Id,
					Kind = ProductionCounterKind.LabMoneySpent,
					Data = ToCounterDto(null, labMoneyCounter.Item1, 0,
						labMoneyCounter.Item2, labMoneyCounter.Item3, labMoneyCounter.Item4)
				});
			}
			else
			{
				var warehouse = building as Warehouse;
				if (warehouse != null && warehouse.IsBuilt)
				{
					(long[], long, int, int) storedCounter = CounterSyncHelper.ReadIntCounter(warehouse.ItemsStoredCounter);
					dto.ProductionCounters.Add(new ProductionCounterDto
					{
						BuildingId = warehouse.Id,
						Kind = ProductionCounterKind.ItemsStored,
						Data = ToCounterDto(storedCounter.Item1, null, storedCounter.Item2, 0.0, storedCounter.Item3, storedCounter.Item4)
					});
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"CaptureProductionCountersOne: {ex.Message}");
		}
	}

	private static void CaptureCityCounters(StatsSyncDto dto)
	{
		try
		{
			var cities = Manager<CityManager>.Current.Cities;
			for (int i = 0; i < cities.Count; i++)
			{
				var city = cities[i];
				if (city == null)
				{
					continue;
				}
				try
				{
					string counterKey = CounterKeyOf(city);
					if (_bypassDedup || !Session.Current.LastCityCountersKey.TryGetValue(city.Id, out var lastKey) || !(lastKey == counterKey))
					{
						// сигнатуру фиксируем только после успешной сборки DTO — как в
						// CaptureCityDemands: null от CaptureCityCountersOne не должен глушить
						// изменение счётчиков до следующей смены сигнатуры или базовой линии
						var countersDto = CaptureCityCountersOne(city);
						if (countersDto != null)
						{
							dto.CityCounters.Add(countersDto);
							if (!_bypassDedup)
							{
								Session.Current.LastCityCountersKey[city.Id] = counterKey;
							}
						}
					}
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"StatsSync.CaptureCityCounters failed: {ex.Message}");
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"CaptureCityCounters: {ex.Message}");
		}
	}

	private static string CounterKeyOf(City city)
	{
		var invariantCulture = CultureInfo.InvariantCulture;
		(long[], long, int, int) builtCounter = CounterSyncHelper.ReadIntCounter(city.BuildingsCounter);
		(long[], long, int, int) removedCounter = CounterSyncHelper.ReadIntCounter(city.BuildingsRemovedCounter);
		(long[], long, int, int) populationCounter = CounterSyncHelper.ReadIntCounter(city.PopulationCounter);
		(long[], long, int, int) deliveredCounter = CounterSyncHelper.ReadIntCounter(city.DeliveredCounter);
		(double[], double, int, int) earnedCounter = CounterSyncHelper.ReadDoubleCounter(city.MoneyEarnedCounter);
		(long[], long, int, int) generatedCounter = CounterSyncHelper.ReadIntCounter(city.PassengersGeneratedCounter);
		(long[], long, int, int) spawnedCounter = CounterSyncHelper.ReadIntCounter(city.PassengersSpawnedCounter);
		(long[], long, int, int) despawnedCounter = CounterSyncHelper.ReadIntCounter(city.PassengersDespawnedCounter);
		(long[], long, int, int) arrivedCounter = CounterSyncHelper.ReadIntCounter(city.PassengersArrivedCounter);
		(long[], long, int, int) selfArrivedCounter = CounterSyncHelper.ReadIntCounter(city.PassengersSelfArrivedCounter);
		// Каждый из десяти счётчиков вносит полный состав lifetime/day/index/хэш —
		// как в DTO. Раньше Index опускался у 7 из 10 (removed, earned, пассажиры):
		// чистый переход дня/индекса без изменения данных не менял ключ, и клиент
		// держал устаревшие day/index (аудит 068-F7)
		return string.Join("/",
			$"{builtCounter.Item2}/{builtCounter.Item3}/{builtCounter.Item4}/{ArrayHash(builtCounter.Item1)}",
			$"{removedCounter.Item2}/{removedCounter.Item3}/{removedCounter.Item4}/{ArrayHash(removedCounter.Item1)}",
			$"{populationCounter.Item2}/{populationCounter.Item3}/{populationCounter.Item4}/{ArrayHash(populationCounter.Item1)}",
			$"{deliveredCounter.Item2}/{deliveredCounter.Item3}/{deliveredCounter.Item4}/{ArrayHash(deliveredCounter.Item1)}",
			$"{earnedCounter.Item2.ToString("R", invariantCulture)}/{earnedCounter.Item3}/{earnedCounter.Item4}/{ArrayHash(earnedCounter.Item1)}",
			$"{generatedCounter.Item2}/{generatedCounter.Item3}/{generatedCounter.Item4}/{ArrayHash(generatedCounter.Item1)}",
			$"{spawnedCounter.Item2}/{spawnedCounter.Item3}/{spawnedCounter.Item4}/{ArrayHash(spawnedCounter.Item1)}",
			$"{despawnedCounter.Item2}/{despawnedCounter.Item3}/{despawnedCounter.Item4}/{ArrayHash(despawnedCounter.Item1)}",
			$"{arrivedCounter.Item2}/{arrivedCounter.Item3}/{arrivedCounter.Item4}/{ArrayHash(arrivedCounter.Item1)}",
			$"{selfArrivedCounter.Item2}/{selfArrivedCounter.Item3}/{selfArrivedCounter.Item4}/{ArrayHash(selfArrivedCounter.Item1)}");
	}

	// Состав одинаков во всех ветках: каждый счётчик вносит lifetime/day/index/хэш —
	// как в DTO. Раньше RunningCosts и lab-счётчики опускали Index (money — и Day):
	// чистый переход дня/индекса без изменения данных не менял сигнатуру, и клиент
	// держал устаревшие day/index (аудит 068-F7)
	private static string ProductionSignature(Building b)
	{
		try
		{
			var invariantCulture = CultureInfo.InvariantCulture;
			var device = b as Device;
			if (device != null)
			{
				(long[], long, int, int) producedCounter = CounterSyncHelper.ReadIntCounter(device.ItemsProducedCounter);
				(double[], double, int, int) costsCounter = CounterSyncHelper.ReadDoubleCounter(device.RunningCostsCounter);
				return $"{producedCounter.Item2}/{producedCounter.Item3}/{producedCounter.Item4}/"
					+ $"{ArrayHash(producedCounter.Item1)}/{costsCounter.Item2.ToString("R", invariantCulture)}/"
					+ $"{costsCounter.Item3}/{costsCounter.Item4}/{ArrayHash(costsCounter.Item1)}";
			}
			var mine = b as Mine;
			if (mine != null)
			{
				(long[], long, int, int) minedCounter = CounterSyncHelper.ReadIntCounter(mine.ResourcesMinedCounter);
				return $"{minedCounter.Item2}/{minedCounter.Item3}/{minedCounter.Item4}/{ArrayHash(minedCounter.Item1)}";
			}
			var lab = b as Lab;
			if (lab != null)
			{
				(long[], long, int, int) labDaysCounter = CounterSyncHelper.ReadIntCounter(lab.DaysCompletedCounter);
				(long[], long, int, int) labItemsCounter = CounterSyncHelper.ReadIntCounter(lab.ItemsSpentCounter);
				(double[], double, int, int) labMoneyCounter = CounterSyncHelper.ReadDoubleCounter(lab.MoneySpentCounter);
				return $"{labDaysCounter.Item2}/{labDaysCounter.Item3}/{labDaysCounter.Item4}/"
					+ $"{ArrayHash(labDaysCounter.Item1)}/{labItemsCounter.Item2}/{labItemsCounter.Item3}/{labItemsCounter.Item4}/"
					+ $"{ArrayHash(labItemsCounter.Item1)}/{labMoneyCounter.Item2.ToString("R", invariantCulture)}/"
					+ $"{labMoneyCounter.Item3}/{labMoneyCounter.Item4}/{ArrayHash(labMoneyCounter.Item1)}";
			}
			var warehouse = b as Warehouse;
			if (warehouse != null)
			{
				(long[], long, int, int) storedCounter = CounterSyncHelper.ReadIntCounter(warehouse.ItemsStoredCounter);
				return $"{storedCounter.Item2}/{storedCounter.Item3}/{storedCounter.Item4}/{ArrayHash(storedCounter.Item1)}";
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"StatsSync.ProductionSignature failed: {ex.Message}");
		}
		return Guid.NewGuid().ToString();
	}
}
