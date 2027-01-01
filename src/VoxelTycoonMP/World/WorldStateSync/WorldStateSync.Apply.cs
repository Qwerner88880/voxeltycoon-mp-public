using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using VoxelTycoon;
using VoxelTycoon.Cities;
using VoxelTycoon.Deposits;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;
// Медленное состояние мира, клиент: запись месторождений, стоимости компаний, фондов городов, связей складов.
public static partial class WorldStateSync
{
	public static bool ApplyingLinks;

	private static FieldInfo _valueField;

	private static FieldInfo _lastFundField;

	internal static Func<int, IStorageNetworkNode> TestNodeLookup;

	internal static Action<IStorageNetworkNode, IStorageNetworkNode, bool> TestLinkApply;

	public static void Apply(string json)
	{
		try
		{
			var worldState = MpJson.Deserialize<WorldStateDto>(json);
			if (worldState == null)
			{
				return;
			}
			MultiplayerState.RunOnMainThread(() =>
			{
				try
				{
					ApplyDeposits(worldState.Deposits);
					ApplyHqLevels(worldState.HqLevels);
					ApplyCompanyValues(worldState.Companies);
					ApplyCityFunds(worldState.Cities);
					ApplyUnits(worldState.Services);
					if (worldState.DisabledLinks != null)
					{
						ApplyLinks(worldState.DisabledLinks);
					}
					else
					{
						// набор не менялся, но часть связей могла не примениться (склада ещё не было,
						// сбой игры) — догоняем с каждой посылкой; расхождений нет — выход сразу
						ConvergeLinks();
					}
				}
				catch (Exception applyError)
				{
					MpLog.Error($"WorldStateSync.Apply(main) failed: {applyError.Message}");
				}
			});
		}
		catch (Exception ex)
		{
			MpLog.Error($"WorldStateSync.Apply failed: {ex.Message}");
		}
	}

	private static void ApplyDeposits(List<DepositDto> deposits)
	{
		if (deposits == null)
		{
			return;
		}
		int failedCount = 0;
		for (int i = 0; i < deposits.Count; i++)
		{
			try
			{
				var deposit = Manager<DepositManager>.Current.FindById(deposits[i].Id);
				if (deposit != null)
				{
					deposit.Count = deposits[i].Count;
				}
				else
				{
					failedCount++;
				}
			}
			catch (Exception swallowed)
			{
				MpLog.WorldFault("WorldStateSync.ApplyDeposits", swallowed);
				failedCount++;
			}
		}
		LogApplyFailures("Deposits", failedCount, deposits.Count);
	}

	private static void ApplyHqLevels(List<int> levels)
	{
		if (levels == null)
		{
			return;
		}
		for (int i = 0; i + 1 < levels.Count; i += 2)
		{
			try
			{
				var company = Manager<CompanyManager>.Current.Get((byte)levels[i]);
				var headquarters = company?.Headquarters;
				if (headquarters != null && headquarters.Level != levels[i + 1])
				{
					headquarters.SetLevel(levels[i + 1]);
					MpLog.Info($"WorldStateSync: HQ компании {levels[i]} -> уровень {levels[i + 1]}");
				}
			}
			catch (Exception ex)
			{
				// уровень придёт снова со следующей посылкой хоста
				MpLog.Error($"WorldStateSync: уровень штаб-квартиры компании {levels[i]} не применён: {ex.Message}");
			}
		}
	}

	private static void ApplyCompanyValues(List<CompanyValueDto> companies)
	{
		if (companies == null)
		{
			return;
		}
		int failedCount = 0;
		for (int i = 0; i < companies.Count; i++)
		{
			try
			{
				var company = Manager<CompanyManager>.Current.Get((byte)companies[i].CompanyId);
				if (company != null)
				{
					var field = _valueField = ResolveField(typeof(Company), "<Value>k__BackingField", _valueField);
					if (field != null)
					{
						field.SetValue(company, companies[i].Value);
					}
				}
				else
				{
					failedCount++;
				}
			}
			catch (Exception swallowed)
			{
				MpLog.WorldFault("WorldStateSync.ApplyCompanyValues", swallowed);
				failedCount++;
			}
		}
		LogApplyFailures("CompanyValues", failedCount, companies.Count);
	}

	private static void ApplyCityFunds(List<CityFundDto> cities)
	{
		if (cities == null)
		{
			return;
		}
		int failedCount = 0;
		for (int i = 0; i < cities.Count; i++)
		{
			// счётчик гранулярен городам: частичный провал (не найден спрос) тоже
			// помечает город неприменённым — иначе метрика "X/Y не применено" занижает потери
			bool cityFailed = false;
			try
			{
				var city = CityIdMap.Find(cities[i].CityId);
				if (city == null)
				{
					cityFailed = true;
				}
				else
				{
					var field = _lastFundField = ResolveField(typeof(City), "<LastFundTime>k__BackingField", _lastFundField);
					if (field != null)
					{
						field.SetValue(city, cities[i].LastFundTime);
					}
					if (cities[i].Closings != null)
					{
						for (int j = 0; j < cities[i].Closings.Count; j++)
						{
							var closing = cities[i].Closings[j];
							var demandItem = FindItemById(closing.ItemId);
							object demandLookup;
							if (demandItem == null)
							{
								demandLookup = null;
							}
							else
							{
								var demands = city.Demands;
								demandLookup = demands?.GetOrDefault(demandItem);
							}
							var demand = (CityDemand)demandLookup;
							if (demand != null)
							{
								var closingField = _closingField = ResolveField(typeof(CityDemand), "_closingWarningValue", _closingField);
								if (closingField != null)
								{
									closingField.SetValue(demand, closing.Warning);
								}
							}
							else
							{
								cityFailed = true;
							}
						}
					}
				}
			}
			catch (Exception swallowed)
			{
				MpLog.WorldFault("WorldStateSync.ApplyCityFunds", swallowed);
				cityFailed = true;
			}
			if (cityFailed)
			{
				failedCount++;
			}
		}
		LogApplyFailures("CityFunds", failedCount, cities.Count);
	}

	// износ юнитов шлёт ProductionSync (~2.5 с); здесь — только счётчики сервиса
	private static void ApplyUnits(List<UnitServiceDto> services)
	{
		if (services == null)
		{
			return;
		}
		int failedCount = 0;
		for (int i = 0; i < services.Count; i++)
		{
			try
			{
				var service = services[i];
				if (service.Data != null)
				{
					var unitWithService = FindUnit(service.VehicleId, service.UnitIndex);
					if (unitWithService != null)
					{
						CounterSyncHelper.WriteIntCounter(unitWithService.ServiceCounter, service.Data, service.Lifetime,
							service.Day, service.Index);
					}
					else
					{
						failedCount++;
					}
				}
			}
			catch (Exception swallowed)
			{
				MpLog.WorldFault("WorldStateSync.ApplyUnits near FindUnit", swallowed);
				failedCount++;
			}
		}
		LogApplyFailures("UnitService", failedCount, services.Count);
	}

	private static void LogApplyFailures(string section, int failed, int total)
	{
		if (failed > 0)
		{
			MpLog.Dbg($"WorldStateSync.Apply{section}: {failed}/{total} не применено (объект отсутствует или ошибка)");
		}
	}

	private static VehicleUnit FindUnit(int vehicleId, int unitIndex)
	{
		var vehicle = VehicleSync.FindByIdSafe(vehicleId);
		if (vehicle == null)
		{
			return null;
		}
		var units = vehicle.Units;
		if (unitIndex < 0 || unitIndex >= units.Count)
		{
			return null;
		}
		return units[unitIndex];
	}

	internal static void ApplyLinksPublic(int[] pairs)
	{
		ApplyLinks(pairs);
	}

	private static void ApplyLinks(int[] pairs)
	{
		if (pairs == null)
		{
			return;
		}
		try
		{
			_desiredDisabledLinks.Clear();
			for (int i = 0; i + 1 < pairs.Length; i += 2)
			{
				_desiredDisabledLinks.Add(LinkKey(pairs[i], pairs[i + 1]));
			}
			NoteLinksDisabledInGame();
			ConvergeLinks();
		}
		catch (Exception ex)
		{
			// клиент: желаемые связи складов; ConvergeLinks повторяется при регистрации
			// узла (OnNodeRegistered) и с каждой посылкой хоста (Apply)
			MpLog.WorldFault("WorldStateSync.ApplyLinks", ex);
		}
	}

	// Связь могла быть выключена ещё в сохранении: мод её не выключал, и без этой записи включение
	// хостом, случившееся до первого снимка, гость не повторил бы никогда.
	private static void NoteLinksDisabledInGame()
	{
		var disabled = ReadDisabledLinkPairs();
		for (int i = 0; disabled != null && i + 1 < disabled.Count; i += 2)
		{
			_appliedDisabledLinks.Add(LinkKey(disabled[i], disabled[i + 1]));
		}
	}

	internal static List<long> TestAppliedSnapshot()
	{
		// lock(new object()) ничего не защищал (запирает свежий объект): доступ к
		// _appliedDisabledLinks однопоточный, снимаем без бессмысленной блокировки
		return new List<long>(_appliedDisabledLinks);
	}

	internal static void TestSeedApplied(params long[] keys)
	{
		foreach (long linkKey in keys)
		{
			_appliedDisabledLinks.Add(linkKey);
		}
	}

	private static void ConvergeLinks()
	{
		try
		{
			var linksToDisable = new List<long>();
			foreach (long desiredDisabledLink in _desiredDisabledLinks)
			{
				if (!_appliedDisabledLinks.Contains(desiredDisabledLink))
				{
					linksToDisable.Add(desiredDisabledLink);
				}
			}
			var linksToEnable = new List<long>();
			foreach (long appliedDisabledLink in _appliedDisabledLinks)
			{
				if (!_desiredDisabledLinks.Contains(appliedDisabledLink))
				{
					linksToEnable.Add(appliedDisabledLink);
				}
			}
			if (linksToDisable.Count == 0 && linksToEnable.Count == 0)
			{
				return;
			}
			if (TestNodeLookup != null && TestLinkApply != null)
			{
				foreach (long linkKey in linksToDisable)
				{
					var storageNetworkNode = TestNodeLookup((int)(linkKey >> 32));
					var targetNode = TestNodeLookup((int)(linkKey & 0xFFFFFFFFu));
					if (storageNetworkNode != null && targetNode != null)
					{
						TestLinkApply(storageNetworkNode, targetNode, arg3: false);
						_appliedDisabledLinks.Add(linkKey);
					}
				}
				foreach (long linkToEnable in linksToEnable)
				{
					var sourceNodeToEnable = TestNodeLookup((int)(linkToEnable >> 32));
					var targetNodeToEnable = TestNodeLookup((int)(linkToEnable & 0xFFFFFFFFu));
					if (sourceNodeToEnable != null && targetNodeToEnable != null)
					{
						TestLinkApply(sourceNodeToEnable, targetNodeToEnable, arg3: true);
						_appliedDisabledLinks.Remove(linkToEnable);
					}
				}
				return;
			}
			var networkManager = LazyManager<StorageNetworkManager>.Current;
			if (StorageLinkIntents.IdToNodeField?.GetValue(networkManager) is not IDictionary nodeMap)
			{
				return;
			}
			ApplyingLinks = true;
			try
			{
				ApplyLinkSetTracked(networkManager, nodeMap, linksToDisable, enabled: false);
				ApplyLinkSetTracked(networkManager, nodeMap, linksToEnable, enabled: true);
			}
			finally
			{
				ApplyingLinks = false;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"WorldStateSync.ConvergeLinks: {ex.Message}");
		}
	}

	// Контракт: вызывается из Postfix патча RegisterNode — узел-триггер уже в
	// _idToNode, поэтому ConvergeLinks применяет и его собственные связи.
	// Из Prefix звать нельзя: узел ещё не в карте, его связи пропускаются (110-F1)
	public static void OnNodeRegistered()
	{
		try
		{
			if (_desiredDisabledLinks.Count != 0 || _appliedDisabledLinks.Count != 0)
			{
				ConvergeLinks();
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"WorldStateSync.OnNodeRegistered failed: {ex.Message}");
		}
	}

	private static void ApplyLinkSetTracked(StorageNetworkManager manager, IDictionary nodeMap, List<long> keys, bool enabled)
	{
		for (int i = 0; i < keys.Count; i++)
		{
			int sourceNodeId = (int)(keys[i] >> 32);
			int targetNodeId = (int)(keys[i] & 0xFFFFFFFFu);
			object sourceValue = nodeMap[sourceNodeId];
			var sourceNode = sourceValue as IStorageNetworkNode;
			object targetValue = nodeMap[targetNodeId];
			var targetNode = targetValue as IStorageNetworkNode;
			if (sourceNode == null || targetNode == null)
			{
				continue;
			}
			try
			{
				manager.SetIsEnabled(sourceNode, targetNode, enabled);
				if (enabled)
				{
					_appliedDisabledLinks.Remove(keys[i]);
				}
				else
				{
					_appliedDisabledLinks.Add(keys[i]);
				}
			}
			catch (Exception ex)
			{
				// клиент: одна связь из набора; ключ не отмечается применённым и останется
				// в диффе ConvergeLinks — ретрай при регистрации узла (OnNodeRegistered)
				// и с каждой посылкой хоста (Apply)
				MpLog.WorldFault("WorldStateSync.ApplyLinkSetTracked", ex);
			}
		}
	}
}
