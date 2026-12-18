using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

// Состав: применение/пересборка/сравнение consist, копирование расписания, события покупки/правки.
public partial class VehicleSync
{
	private static readonly MethodInfo RaiseBoughtEventMethod = typeof(VehicleManager).GetMethod("RaiseBoughtEvent",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly MethodInfo RaiseEditedEventMethod = typeof(VehicleManager).GetMethod("RaiseEditedEvent",
		BindingFlags.Instance | BindingFlags.NonPublic);

	public static void CopyScheduleFromSource(Vehicle copy, int sourceVehicleId)
	{
		try
		{
			if (sourceVehicleId == 0 || copy == null)
			{
				return;
			}
			var sourceVehicles = Manager<CompanyManager>.Current.GetAll();
			var trackUnits = new List<TrackUnit>();
			for (int i = 0; i < sourceVehicles.Count; i++)
			{
				var unitsOfSource = LazyManager<TrackUnitManager>.Current.GetAll(sourceVehicles[i]);
				for (int j = 0; j < unitsOfSource.Count; j++)
				{
					trackUnits.Add(unitsOfSource[j]);
				}
			}
			for (int i = 0; i < trackUnits.Count; i++)
			{
				var trackUnit = trackUnits[i];
				var vehicle = trackUnit as Vehicle;
				if (vehicle != null && vehicle.Id == sourceVehicleId)
				{
					// id источника приходит из сети (VehiclePurchaseIntent.VehicleId):
					// свой UI чужие машины не предлагает, но изменённый клиент прислал
					// любой id. Без сверки компании (та же, что в клиентском гейте
					// DepotWindow_CopyVehicle_Patch) хост копировал бы расписание, а с
					// ним и маршрут (VehicleRoute.Set в CopyScheduleFrom), конкурента
					// на машину покупателя
					if (CompanyRegistry.IsSeparate && vehicle.Company != copy.Company)
					{
						MpLog.Info(
							$"VEHICLE copy: source vehicle {sourceVehicleId} belongs to another company "
								+ $"(source={(vehicle.Company != null ? vehicle.Company.Id.ToString() : "?")}) — schedule copy denied");
						return;
					}
					RouteSync.SuppressRouteEvents = true;
					try
					{
						copy.CopyScheduleFrom(vehicle);
					}
					finally
					{
						RouteSync.SuppressRouteEvents = false;
					}
					MpLog.Info(
						$"VEHICLE copy: schedule copied from vehicle {sourceVehicleId} "
							+ $"(route={(vehicle.Route != null ? vehicle.Route.Name : "none")})");
					return;
				}
			}
			MpLog.Info($"VEHICLE copy: source vehicle {sourceVehicleId} not found for schedule copy");
		}
		catch (Exception ex)
		{
			MpLog.Error($"CopyScheduleFromSource failed: {ex.Message}");
		}
	}

	public static void RaiseEditedEvent(Vehicle vehicle)
	{
		try
		{
			RaiseEditedEventMethod?.Invoke(LazyManager<VehicleManager>.Current, new object[] { vehicle });
		}
		catch (Exception ex)
		{
			MpLog.Error($"RaiseEditedEvent (reflection) failed: {ex.Message}");
		}
	}

	public static void RaiseBoughtEvent(Vehicle vehicle)
	{
		try
		{
			RaiseBoughtEventMethod?.Invoke(LazyManager<VehicleManager>.Current, new object[] { vehicle });
		}
		catch (Exception ex)
		{
			MpLog.Error($"RaiseBoughtEvent (reflection) failed: {ex.Message}");
		}
	}

	public static bool ApplyConsist(Vehicle vehicle, VehicleConsistItemDto[] consist)
	{
		if (consist == null)
		{
			return true;
		}
		bool success = true;
		for (int i = 0; i < consist.Length; i++)
		{
			if (AddConsistItem(vehicle, consist[i], i) == null)
			{
				success = false;
			}
		}
		try
		{
			vehicle.InvalidateUnitsCollection(false);
			MpLog.Info($"VEHTRACE consist finalized: vehicle {vehicle.Id} units={vehicle.Units.Count} length={vehicle.Length:0.#}");
		}
		catch (Exception)
		{
			MpLog.Error("ApplyConsist InvalidateUnitsCollection failed: assembly considered FAILED");
			success = false;
		}
		if (vehicle.Units.Count == 0)
		{
			success = false;
		}
		return success;
	}

	public static bool ReshapeConsist(Vehicle vehicle, VehicleConsistItemDto[] target)
	{
		if (target == null || target.Length == 0)
		{
			return false;
		}
		try
		{
			// Снимок исходного состава: Consist.Items — живой view, а AddConsistItem
			// делает Insert и наращивает его ПОД циклом. Раньше matched[] создавался по
			// исходному count, и после первого добавления чтение matched[j] падало
			// IndexOutOfRange — ЛЮБАЯ правка состава с добавлением вагона отбрасывалась
			// как Rejected (catch ниже). Мэтчимся только с исходными элементами:
			// добавленные — это ровно непарные target-записи.
			var liveItems = vehicle.Consist.Items;
			var items = new List<VehicleRecipeInstance>(liveItems.Count);
			for (int snapshotIndex = 0; snapshotIndex < liveItems.Count; snapshotIndex++)
			{
				items.Add(liveItems[snapshotIndex]);
			}
			bool[] matched = new bool[items.Count];
			int keptCount = 0;
			for (int i = 0; i < target.Length; i++)
			{
				// Спаривание в два прохода: сначала элемент с тем же грузом. Одного рецепта
				// мало: при удалении среднего вагона номера сдвигаются, и груз цели доставался
				// чужому вагону — его хранилище заменялось пустым
				int keptIndex = FindKeptItem(items, matched, target[i], sameCargo: true);
				if (keptIndex < 0)
				{
					keptIndex = FindKeptItem(items, matched, target[i], sameCargo: false);
				}
				if (keptIndex < 0)
				{
					if (AddConsistItem(vehicle, target[i], i) == null)
					{
						return false;
					}
					continue;
				}
				matched[keptIndex] = true;
				keptCount++;
				// Правка груза у сохранённого вагона: без применения груза цели выбор гостя терялся
				ApplyItemCargo(items[keptIndex], target[i]);
			}
			int removedCount = 0;
			for (int i = 0; i < items.Count; i++)
			{
				if (!matched[i])
				{
					vehicle.Consist.Remove(items[i]);
					removedCount++;
				}
			}
			if (!SequenceMatches(vehicle, target))
			{
				MpLog.Info("ReshapeConsist: final order != target — rebuilding in exact order (state sacrificed)");
				try
				{
					vehicle.Consist.Clear();
				}
				catch (Exception ex)
				{
					MpLog.Error($"ReshapeConsist clear failed: {ex.Message}");
					return false;
				}
				for (int i = 0; i < target.Length; i++)
				{
					if (AddConsistItem(vehicle, target[i], i) == null)
					{
						// частичный провал перестройки: выходим с false — единственный
						// вызывающий (ReshapeViaDraft на хосте) выбрасывает черновик и
						// отвергает правку, оригинал нетронут. Fleet-miss — клиентский
						// механизм, на хостовый черновик он не действует
						ComplainOnce(vehicle.Id, $"ReshapeConsist partial fail at {i}/{target.Length} — draft discarded, edit rejected");
						return false;
					}
				}
			}
			try
			{
				vehicle.InvalidateUnitsCollection(false);
			}
			catch (Exception ex)
			{
				MpLog.Error($"ReshapeConsist InvalidateUnitsCollection failed: {ex.Message}");
				return false;
			}
			MpLog.Info(
				$"ReshapeConsist: kept {keptCount} stateful item(s), rebuilt "
					+ $"{target.Length - keptCount}, removed {removedCount}; units={vehicle.Units.Count}");
			return vehicle.Units.Count > 0;
		}
		catch (Exception ex)
		{
			MpLog.Error($"ReshapeConsist failed: {ex.Message}");
			return false;
		}
	}

	// Индекс неспаренного исходного элемента под запись нового состава: рецепт, ливрея,
	// разворот и секции — всегда, груз — когда он требуется. -1 = подходящего нет
	private static int FindKeptItem(List<VehicleRecipeInstance> items, bool[] matched, VehicleConsistItemDto target,
		bool sameCargo)
	{
		for (int j = 0; j < items.Count; j++)
		{
			if (!matched[j] && InstanceMatches(items[j], target) && (!sameCargo || CargoItemIdOf(items[j]) == target.StorageItemId))
			{
				return j;
			}
		}
		return -1;
	}

	// Груз элемента состава — как в снимке состава (VehicleSync.CaptureRecipeInstance):
	// груз первого вагона с непустым хранилищем; 0 — непустых нет
	private static int CargoItemIdOf(VehicleRecipeInstance instance)
	{
		var sections = instance.Sections;
		for (int i = 0; i < sections.Count; i++)
		{
			var units = sections[i].Units;
			for (int j = 0; j < units.Count; j++)
			{
				var unit = units[j];
				if (unit.HasStorages() && unit.Storage != null && unit.Storage.Item != null)
				{
					return unit.Storage.Item.AssetId;
				}
			}
		}
		return 0;
	}

	private static bool SequenceMatches(Vehicle vehicle, VehicleConsistItemDto[] target)
	{
		try
		{
			var items = vehicle.Consist.Items;
			if (items.Count != target.Length)
			{
				return false;
			}
			for (int i = 0; i < target.Length; i++)
			{
				if (!InstanceMatches(items[i], target[i]))
				{
					return false;
				}
			}
			return true;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("VehicleSync.SequenceMatches", swallowed);
			return false;
		}
	}

	// Груз сохранённого при правке элемента состава — как в новом элементе, всем вагонам
	// с хранилищем. Не менявшийся груз вагон не трогает: замена хранилища опустошила бы
	// гружёный вагон. Сбой применения уходит в общий catch ReshapeConsist — правка отклоняется
	private static void ApplyItemCargo(VehicleRecipeInstance instance, VehicleConsistItemDto item)
	{
		var sections = instance.Sections;
		for (int i = 0; i < sections.Count; i++)
		{
			var units = sections[i].Units;
			for (int j = 0; j < units.Count; j++)
			{
				var unit = units[j];
				if (!unit.HasStorages())
				{
					continue;
				}
				var storage = unit.Storage;
				int currentItemId = storage != null && storage.Item != null ? storage.Item.AssetId : 0;
				if (currentItemId == item.StorageItemId)
				{
					continue;
				}
				StorageHelper_Set_Patch.Applying = true;
				try
				{
					if (item.StorageItemId != 0
						&& LazyManager<StorageManager>.Current.TryGetStorage(unit.SharedData.AssetId, item.StorageItemId, out var chosen))
					{
						StorageHelper.Set(unit, false, chosen);
					}
					else
					{
						StorageHelper.Set(unit, true, null);
					}
				}
				finally
				{
					StorageHelper_Set_Patch.Applying = false;
				}
			}
		}
	}

	private static bool InstanceMatches(VehicleRecipeInstance instance, VehicleConsistItemDto target)
	{
		try
		{
			if (instance.Original.AssetId != target.RecipeId || instance.Flipped != target.Flipped)
			{
				return false;
			}
			if ((instance.LiveryName ?? string.Empty) != (target.Livery ?? string.Empty))
			{
				return false;
			}
			var sections = instance.Original.Sections;
			if (sections == null || sections.Length == 0)
			{
				return true;
			}
			var instanceSections = instance.Sections;
			for (int i = 0; i < sections.Length; i++)
			{
				int actualCount = 0;
				if (i < instanceSections.Count)
				{
					int count = instanceSections[i].Units.Count;
					int unitsPerSection = sections[i].Units != null ? sections[i].Units.Length : 0;
					actualCount = unitsPerSection > 0 ? (count / unitsPerSection) : 0;
				}
				int targetCount = 0;
				if (target.SectionCounts != null && i < target.SectionCounts.Length)
				{
					targetCount = target.SectionCounts[i];
				}
				if (actualCount != targetCount)
				{
					return false;
				}
			}
			return true;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("VehicleSync.InstanceMatches", swallowed);
			return false;
		}
	}

	// Имя ливреи допускается только таким, какое игра способна записать в сейв: при
	// сохранении VehicleConsist.Write ищет имя среди выборочных ливреек рецепта и падает
	// на незнакомом — один интент гостя делал мир хоста несохраняемым. Всё незнакомое
	// заменяется стандартным, как это делает чтение сейва
	private static string SafeLiveryName(VehicleRecipe recipe, string liveryName)
	{
		if (string.IsNullOrEmpty(liveryName))
		{
			return "default";
		}
		if (liveryName == "default")
		{
			return liveryName;
		}
		var liveries = LazyManager<VehicleRecipeLiveryManager>.Current.GetSelectableLiveries(recipe);
		for (int i = 0; i < liveries.Count; i++)
		{
			if (liveries[i].Name == liveryName)
			{
				return liveryName;
			}
		}
		return "default";
	}

	private static VehicleRecipeInstance AddConsistItem(Vehicle vehicle, VehicleConsistItemDto item, int? index)
	{
		if (!LazyManager<VehicleRecipeManager>.Current.TryGet(item.RecipeId, out var recipe))
		{
			MpLog.Error($"ApplyConsist: unknown recipe {item.RecipeId}");
			return null;
		}
		try
		{
			string liveryName = SafeLiveryName(recipe, item.Livery);
			var instance = vehicle.Consist.Add(recipe, liveryName, index);
			instance.Flipped = item.Flipped;
			var sections = recipe.Sections;
			if (sections != null)
			{
				Storage storage = default;
				for (int i = 0; i < sections.Length; i++)
				{
					var section = sections[i];
					int sectionCount = section.Count;
					if (item.SectionCounts != null && i < item.SectionCounts.Length)
					{
						// клиентское число секций клампится рецептом:
						// оценка цены уже клампилась, а сборка — нет (кредиты + DoS хоста)
						sectionCount = Mathf.Clamp(item.SectionCounts[i], section.MinCount, section.MaxCount);
					}
					var sectionInstance = instance.Add(section);
					for (int j = 0; j < sectionCount; j++)
					{
						var units = section.Units;
						if (units == null)
						{
							continue;
						}
						var vehicleRecipeSectionUnits = units;
						foreach (var sectionUnit in vehicleRecipeSectionUnits)
						{
							var unit = sectionInstance.Add(sectionUnit.Unit, (VehicleUnit.CloneOptions)1);
							unit.Flipped = sectionUnit.Flipped ^ item.Flipped;
							unit.TrySetLivery(liveryName);
							if (!unit.HasStorages())
							{
								continue;
							}
							try
							{
								StorageHelper_Set_Patch.Applying = true;
								try
								{
									if (item.StorageItemId != 0
										&& LazyManager<StorageManager>.Current.TryGetStorage(unit.SharedData.AssetId,
											item.StorageItemId, out storage))
									{
										StorageHelper.Set(unit, false, storage);
									}
									else
									{
										StorageHelper.Set(unit, true, null);
									}
								}
								finally
								{
									StorageHelper_Set_Patch.Applying = false;
								}
							}
							catch (Exception ex)
							{
								MpLog.Error($"ApplyConsist storage failed: {ex.Message}");
							}
						}
					}
				}
			}
			return instance;
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyConsist item failed: {ex.Message}");
			return null;
		}
	}
}
