using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Recipes;
using VoxelTycoon.Researches;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

// Применение на клиенте: склады (в т.ч. routed-груз), устройства (рецепты/порты/фильтры/буферы), шахты/лабы.
public partial class ProductionSync
{
	private static readonly FieldInfo DeviceStateField = typeof(Device).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo DeviceUpdateStateField = typeof(Device).GetField("_updateState",
		BindingFlags.Instance | BindingFlags.NonPublic);

	// кэш отражения износа: сеттер WearTime приватный (VehicleUnit.cs), резолв раз,
	// а не на каждую запись юнита каждого снимка (~2.5с)
	private static readonly PropertyInfo VehicleUnitWearTimeProperty = typeof(VehicleUnit).GetProperty("WearTime");

	public static bool ApplyingDeviceState;

	// кэш отражения полей Mine/Lab: резолв FieldInfo раз на тип, а не на каждое применение
	// снимка (~2.5с) — тот же приём, что AssetIdProps (Helpers); отсутствие поля тоже кэшируется
	private static readonly Dictionary<(Type type, string name), FieldInfo> MineLabFields = new();

	private static FieldInfo MineLabFieldOf(Type type, string name)
	{
		if (!MineLabFields.TryGetValue((type, name), out var field))
		{
			MineLabFields[(type, name)] = field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
		}
		return field;
	}

	private static void ApplyMineLabState(Building building, DeviceStateDto state)
	{
		try
		{
			SetTypedEnumFieldOn(building, "_state", state.State);
			SetTypedEnumFieldOn(building, "_updateState", state.State);
			MineLabFieldOf(building.GetType(), "_elapsedTime")?.SetValue(building, state.ElapsedTime);
			// флаг включённости шахты: раньше не доезжал от хоста вовсе. Вызов идёт под
			// ApplyingDeviceState=true — Mine_SetIsEnabled_Patch пропустит его в оригинал
			// (RunOriginal), петли «клиент→хост→клиент» не возникает
			if (building is Mine mine && mine.IsEnabled != state.IsEnabled)
			{
				mine.IsEnabled = state.IsEnabled;
			}
			// лаборатория: сеттер при смене флага сбрасывает State в Idle (побочный
			// эффект игры) и затёр бы только что применённый State — пишем поле напрямую.
			// Петли нет: клиентский тоггл лаборатории до хоста довозится отдельным
			// интентом (лаборатории симулируются только на хосте)
			if (building is Lab lab && lab.IsEnabled != state.IsEnabled)
			{
				typeof(Lab).GetField("_isEnabled", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(lab, state.IsEnabled);
			}
#if GAME_089
			bool flooded = false;
#else
			bool flooded = building.IsFlooded;
#endif
			ClearMineLabUpdateStateIfFlooded(building, flooded);
			bool isActive = !flooded && IsActiveState(building, state.State);
			try
			{
				var field = MineLabFieldOf(building.GetType(), "_animationState");
				if (field != null)
				{
					object raw = field.GetValue(building);
					var animation = raw as AnimationState;
					if (animation != null)
					{
						animation.speed = isActive ? 1f : 0f;
					}
				}
			}
			catch (Exception ex)
			{
				// клиент: анимация устройства отражением; следующий снимок производства перезапустит
				MpLog.Swallowed("ProductionSync.ApplyMineLabState: animation", ex);
			}
			try
			{
				var smokesField = MineLabFieldOf(building.GetType(), "_smokes");
				if (smokesField == null || smokesField.GetValue(building) is not Smoke[] smokes)
				{
					return;
				}
				for (int i = 0; i < smokes.Length; i++)
				{
					var smoke = smokes[i];
					if (smoke.OrNull()?.ParticleSystem == null)
					{
						continue;
					}
					if (isActive)
					{
						if (!smokes[i].ParticleSystem.isPlaying)
						{
							smokes[i].ParticleSystem.Play();
						}
					}
					else if (smokes[i].ParticleSystem.isPlaying)
					{
						smokes[i].ParticleSystem.Stop();
					}
				}
			}
			catch (Exception ex)
			{
				// клиент: дымовые частицы устройства; следующий снимок производства перезапустит
				MpLog.Swallowed("ProductionSync.ApplyMineLabState: smokes", ex);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyMineLabState failed: {ex.Message}");
		}
	}

	private static void ClearMineLabUpdateStateIfFlooded(Building building, bool flooded)
	{
		if (flooded)
		{
			MineLabFieldOf(building.GetType(), "_updateState")?.SetValue(building, null);
		}
	}

	// Поле состояния устройства: у Lab это _state/_updateState (LabState и LabState?), у Mine состояние —
	// автосвойство State (поле-«хвост» <State>k__BackingField) и _updateState типа MineState?.
	// Раньше искалось только прямое поле по имени без базовых типов и без Nullable: Mine не получала
	// состояние вообще, а на _updateState падало «Type provided must be an Enum».
	private static void SetTypedEnumFieldOn(Building building, string field, int value)
	{
		try
		{
			FieldInfo enumField = null;
			string[] names = field == "_state" ? new[] { "_state", "<State>k__BackingField" } : new[] { field };
			for (var type = building.GetType(); type != null && enumField == null; type = type.BaseType)
			{
				foreach (string name in names)
				{
					enumField = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
					if (enumField != null)
					{
						break;
					}
				}
			}
			if (enumField == null)
			{
				return;
			}
			var fieldType = Nullable.GetUnderlyingType(enumField.FieldType) ?? enumField.FieldType;
			if (fieldType.IsEnum)
			{
				// для Nullable<enum> SetValue принимает упакованное значение базового enum
				enumField.SetValue(building, Enum.ToObject(fieldType, value));
			}
			else if (fieldType == typeof(int))
			{
				enumField.SetValue(building, value);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ProductionSync.SetTypedEnumFieldOn failed: {ex.Message}");
		}
	}

	public static void ApplyStorages(NetMessage msg)
	{
		if (msg.StorageSnapshot == null)
		{
			return;
		}
		var storageSnapshot = msg.StorageSnapshot;
		// постройки всего снимка разрешаются одним батч-проходом по миру (StorageSnapshotRefs)
		var snapshotRefs = StorageSnapshotRefs.BatchOf(storageSnapshot);
		for (int storageIndex = 0; storageIndex < storageSnapshot.Length; storageIndex++)
		{
			var storage = storageSnapshot[storageIndex];
			if (storage.VehicleId != 0 && VehicleSync.FindByIdSafe(storage.VehicleId) == null)
			{
				// первая отложенная запись сессии фиксирует мир очереди: его сверяет
				// ApplyDeferredStorageEntries, чтобы хвосты прошлого мира не применялись в новом
				DeferredWorldId ??= MultiplayerState.WorldInstanceId;
				if (!Session.Current.PendingByVehicle.TryGetValue(storage.VehicleId, out var queued))
				{
					queued = new List<StorageEntryDto>();
					Session.Current.PendingByVehicle[storage.VehicleId] = queued;
				}
				queued.Add(storage);
			}
			else
			{
				ApplyEntry(storage, snapshotRefs.For(storageIndex));
			}
		}
	}

	// Клиент: применить запись о складе (здания или юнита машины). Порядок: износ -> появление/
	// снятие склада у юнита -> поиск склада (нет — отложить и запросить ресинк) -> смена типа
	// склада/груза -> содержимое.
	private static void ApplyEntry(StorageEntryDto entry, StorageSnapshotRefs refs = default)
	{
		try
		{
			// юнит резолвится один раз на запись и передаётся дальше: раньше ApplyWear/
			// ApplyUnitStorageChange/FindStorage/RefitIfChanged могли звать
			// TrackUnitManager.FindById до четырёх раз на одну запись юнита
			var unit = entry.VehicleId != 0 ? FindUnit(entry) : null;
			ApplyWear(entry, unit);
			if (entry.VehicleId != 0 && ApplyUnitStorageChange(entry, unit))
			{
				return;
			}
			var currentStorage = FindOrRestoreStorage(entry, unit, refs);
			if (currentStorage == null)
			{
				return;
			}
			if (RefitIfChanged(entry, currentStorage, unit, refs))
			{
				return;
			}
			var currentItemStorage = currentStorage as ItemStorage;
			if (currentItemStorage != null
				&& ((currentStorage.Item?.AssetId ?? 0) == entry.ItemId || entry.Count <= 0))
			{
				ApplyItemStorageContents(currentItemStorage, entry, currentStorage.Capacity, refs);
			}
			else
			{
				// склад есть, но запись неприменима: склад не ItemStorage (единственный
				// подкласс Storage сегодня — ветка защитная) либо предмет разошёлся, а
				// шаблона на рефит в записи нет (StorageTargetId == 0 — RefitIfChanged
				// выше вернул false). Раньше такая запись глоталась молча, хотя
				// отложенный путь на тот же случай репортит ошибку (ApplyDeferredEntry);
				// без репорта расхождение невидимо — полный срез раз в 20с повторил бы
				// то же молча
				string notApplicableReason = currentItemStorage == null
					? $"storage is not ItemStorage ({currentStorage.GetType().Name})"
					: $"item mismatch entry={entry.ItemId} storage={currentStorage.Item?.AssetId ?? 0} (no refit template)";
				NoteApplyMismatch($"cannot apply storage entry: {notApplicableReason}");
			}
		}
		catch (Exception entryError)
		{
			MpLog.Error($"ApplyEntry failed: {entryError.Message}");
		}
	}

	// Юнит машины: склад появился, исчез или его нет и быть не должно. true = запись обработана целиком.
	// Юнит передаётся из ApplyEntry (резолв один на запись).
	private static bool ApplyUnitStorageChange(StorageEntryDto entry, VehicleUnit unit)
	{
		if (unit != null && unit.Storage == null && entry.StorageTargetId != 0)
		{
			try
			{
				var resolvedUnitStorage = ResolveEntryStorage(entry);
				if (resolvedUnitStorage != null)
				{
					StorageHelper_Set_Patch.Applying = true;
					try
					{
						StorageHelper.Set(unit, false, resolvedUnitStorage);
					}
					finally
					{
						StorageHelper_Set_Patch.Applying = false;
					}
					var storage = unit.Storage;
					var itemStorage = storage as ItemStorage;
					if (itemStorage != null && entry.Count > 0)
					{
						ApplyItemStorageContents(itemStorage, entry, unit.Storage.Capacity);
					}
					return true;
				}
			}
			catch (Exception ex)
			{
				MpLog.Error($"ApplyEntry create-storage failed: {ex.Message}");
			}
		}
		if (unit != null && unit.Storage != null && entry.StorageTargetId == 0 && entry.ItemId == 0 && entry.Count == 0)
		{
			try
			{
				StorageHelper_Set_Patch.Applying = true;
				try
				{
					StorageHelper.Set(unit, true, null);
					return true;
				}
				finally
				{
					StorageHelper_Set_Patch.Applying = false;
				}
			}
			catch (Exception swallowed)
			{
				// клиент: автоснос склада юнита при пустой записи; следующий снимок переприменит
				MpLog.WorldFault("ProductionSync.ApplyUnitStorageChange", swallowed);
				return true;
			}
		}
		// wear-only запись юнита БЕЗ склада (электровозы и т.п.): износ применён
		// выше, склада не существует и не должно — деферить нечего. Раньше
		// FindStorage==null -> дефер + resync -> вечный цикл full-resync
		// каждые 5-7.5с у каждой машины без склада
		return unit != null && unit.Storage == null && entry.StorageTargetId == 0 && entry.ItemId == 0 && entry.Count == 0;
	}

	// Склад, к которому относится запись. Если у здания склада ещё нет — пробуем восстановить;
	// не вышло — запись откладывается, запрашивается ресинк, возвращается null.
	private static Storage FindOrRestoreStorage(StorageEntryDto entry, VehicleUnit unit, StorageSnapshotRefs refs)
	{
		var currentStorage = FindStorage(entry, unit, refs);
		if (currentStorage != null)
		{
			string deferredEntryKey = DeferredKey(entry);
			if (Session.Current.DeferredStorageEntries.ContainsKey(deferredEntryKey))
			{
				// вместе с метками попыток/первого появления: протухшая метка давала
				// повторному деферу того же ключа мгновенный give-up
				ForgetDeferredEntry(deferredEntryKey);
				MpLog.Dbg($"PROD-STORAGE: removed stale deferred entry for {deferredEntryKey}");
			}
			return currentStorage;
		}
		string missingStorageReason = "building";
		var building = entry.Building != null ? refs.EntryBuilding(entry) : null;
		if (building == null && entry.Building != null)
		{
			missingStorageReason = "building-not-found";
		}
		else
		{
			var storageBuilding = building as StorageNetworkBuilding;
			if (storageBuilding != null && storageBuilding.Storage == null)
			{
				missingStorageReason = "building-no-storage";
				currentStorage = TryRestoreStorage(storageBuilding, entry);
			}
			else if (building != null)
			{
				missingStorageReason = $"building-wrong-type:{building.GetType().Name}";
			}
			else if (entry.VehicleId != 0)
			{
				missingStorageReason = $"vehicle-not-found:{entry.VehicleId}";
			}
			else
			{
				// неадресуемая запись: ни рефа здания, ни машины. Валидная запись хоста
				// всегда адресована (CollectStorage ставит Building, записи юнитов —
				// VehicleId), так что это malformed-вход. Деферить бессмысленно: цель
				// не появится никогда, а несколько таких записей копились под общим
				// ключом "dv:0:0" (затирая друг друга) и после 20 попыток выбрасывались
				// без ресинка и репорта — обе ветки GiveUpOnDeferred требуют непустой
				// адрес. Репортим сразу, как прочую невалидность входа от хоста
				NoteApplyMismatch(
					$"storage entry has neither building nor vehicle (item={entry.ItemId} count={entry.Count})");
				return null;
			}
		}
		if (currentStorage == null)
		{
			Session.Current.DeferredStorageEntries[DeferredKey(entry)] = entry;
			// первая отложенная запись сессии фиксирует мир очереди (см. ApplyStorages)
			DeferredWorldId ??= MultiplayerState.WorldInstanceId;
			MpLog.Info($"PROD-STORAGE deferred ({missingStorageReason}) saved, pending={Session.Current.DeferredStorageEntries.Count} — resync requested");
			RequestProductionResync();
			return null;
		}
		MpLog.Info("PROD-STORAGE restored (building-no-storage) — applying entry");
		ForgetDeferredEntry(DeferredKey(entry));
		return currentStorage;
	}

	// Тип склада или груз в записи отличается от локального: создать склад нужного типа заново и наполнить его.
	// true = запись обработана (в том числе со сбоем), false = тип и груз совпадают.
	private static bool RefitIfChanged(StorageEntryDto entry, Storage currentStorage, VehicleUnit unit,
		StorageSnapshotRefs refs = default)
	{
		int storageTargetId = 0;
		try
		{
			storageTargetId = currentStorage.SharedData?.AssetId ?? 0;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ProductionSync.RefitIfChanged failed (#2): {ex.Message}");
		}
		int currentItemId = 0;
		try
		{
			currentItemId = currentStorage.Item?.AssetId ?? 0;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ProductionSync.RefitIfChanged failed: {ex.Message}");
		}
		if (entry.StorageTargetId == 0 || entry.ItemId == 0 || storageTargetId == entry.StorageTargetId && currentItemId == entry.ItemId)
		{
			return false;
		}
		try
		{
			var requestedStorage = ResolveEntryStorage(entry);
			if (requestedStorage == null)
			{
				return true;
			}
			Storage replacementStorage = null;
			var targetStorageBuilding = entry.Building != null ? refs.EntryBuilding(entry) as StorageNetworkBuilding : null;
			if (targetStorageBuilding != null)
			{
				// через StorageHelper.Set, а не прямой записью Storage: сеттер не трогает
				// Refitable, и локальный авто-рефит клиента мог сменить тип склада до
				// следующего снимка. Предмет задан (гард выше) — по конвенции мода
				// (HandleStorageItemIntent) Refitable=false. Шаблон передаём как есть:
				// Set сам делает Instantiate() (StorageHelper.cs), как и ветка юнита ниже —
				// преждевременный Instantiate дал бы вторую, выбрасываемую копию
				StorageHelper_Set_Patch.Applying = true;
				try
				{
					StorageHelper.Set(targetStorageBuilding, false, requestedStorage);
				}
				finally
				{
					StorageHelper_Set_Patch.Applying = false;
				}
				replacementStorage = targetStorageBuilding.Storage;
			}
			else if (entry.VehicleId != 0 && unit != null)
			{
				StorageHelper_Set_Patch.Applying = true;
				try
				{
					StorageHelper.Set(unit, false, requestedStorage);
				}
				finally
				{
					StorageHelper_Set_Patch.Applying = false;
				}
				replacementStorage = unit.Storage;
			}
			var replacementItemStorage = replacementStorage as ItemStorage;
			if (replacementItemStorage != null)
			{
				ApplyItemStorageContents(replacementItemStorage, entry, replacementStorage.Capacity, refs);
			}
		}
		catch (Exception refitError)
		{
			MpLog.Error($"ApplyEntry refit failed: {refitError.Message}");
		}
		return true;
	}

	private static void ApplyItemStorageContents(ItemStorage itemStorage, StorageEntryDto entry, int capacity,
		StorageSnapshotRefs refs = default)
	{
		// F041: до применения — частичность захвата. Хост видел больше маршрутов,
		// чем довёз (RoutedGroupTotal > Cargoes): применяем что есть (лучше, чем
		// plain-заглушка), но захват полным НЕ считаем и добиваемся сходимости —
		// запрос ресинка уходит до локального применения, оба пути независимы.
		NotePartialRoutedCapture(entry);
		if (entry.Cargoes != null && entry.Cargoes.Length != 0)
		{
			try
			{
				if (RebuildRoutedCargoes(itemStorage, entry, capacity, refs))
				{
					// хост шлёт Count по ВСЕМУ складу (routed + plain): добираем
					// plain-часть — остаток entry.Count − маршрутизированные раньше
					// молча терялся при смешанном составе
					TopUpPlainCargoes(itemStorage, entry.Count, capacity);
					return;
				}
			}
			catch (Exception ex)
			{
				MpLog.Error($"ApplyItemStorageContents routed failed: {ex.Message}");
			}
		}
		// записи без Cargoes предшествует вычистка фантомных маршрутов: SetCount
		// при равном счётчике — no-op, и призрачные Route-грузы жили на клиенте вечно
		RemoveRoutedCargoes(itemStorage);
		// клампим 0..Capacity, как игра при чтении своих данных (ItemStorage.Read):
		// отрицательный Count из мусорной записи кинул бы из SetCount исключение уже
		// ПОСЛЕ вычистки маршрутов — запись осталась бы применённой наполовину
		itemStorage.SetCount(Math.Max(0, Math.Min(entry.Count, capacity)));
	}

	// F041: захват routed-грузов неполон — сообщить и запросить полный срез.
	// Машины — точечным ресинком (дешёвый, адресный, 10с/машина); здания —
	// NoteApplyMismatch (лог + троттл 5с ProductionResyncRequest). Частичный
	// случай достижим только при Capacity свыше предохранителя провода либо при
	// нарушении инварианта «грузов ≤ Capacity» — тротлы гарантируют медленный,
	// видимый в логах цикл, а не тишину и не горячую петлю.
	private static void NotePartialRoutedCapture(StorageEntryDto entry)
	{
		if (!RoutedCargoCapture.IsPartialCapture(entry))
		{
			return;
		}
		int captured = entry.Cargoes?.Length ?? 0;
		if (entry.VehicleId != 0)
		{
			RequestVehicleResync(entry.VehicleId);
			return;
		}
		NoteApplyMismatch(
			$"routed capture partial: storage {(entry.Building != null ? $"@{entry.Building.X},{entry.Building.Z}" : "vehicle-unit")} "
				+ $"got {captured} of {entry.RoutedGroupTotal} route groups");
	}

	// Добор plain-грузов поверх маршрутизированных: SetCount игры ДОБАВЛЯЕТ plain-грузы
	// с конца и не трогает уже стоящие routed — зовём только на увеличение
	private static void TopUpPlainCargoes(ItemStorage itemStorage, int hostCount, int capacity)
	{
		var cargoList = GetCargoesField()?.GetValue(itemStorage) as IList;
		if (cargoList == null || cargoList.Count >= hostCount)
		{
			return;
		}
		itemStorage.SetCount(Math.Min(hostCount, capacity));
	}

	// Удаление всех маршрутизированных грузов (Route != null) из списка склада
	private static void RemoveRoutedCargoes(ItemStorage itemStorage)
	{
		var cargoList = GetCargoesField()?.GetValue(itemStorage) as IList;
		if (cargoList == null)
		{
			return;
		}
		for (int i = cargoList.Count - 1; i >= 0; i--)
		{
			if (cargoList[i] is Cargo cargo && cargo.Route != null)
			{
				cargoList.RemoveAt(i);
			}
		}
	}

	private static bool RebuildRoutedCargoes(ItemStorage itemStorage, StorageEntryDto entry, int capacity,
		StorageSnapshotRefs refs)
	{
		var cargoList = GetCargoesField()?.GetValue(itemStorage) as IList;
		var cargoItem = itemStorage.Item;
		if (cargoList == null || cargoItem == null)
		{
			return false;
		}
		int totalCargoCount = 0;
		var cargoes = entry.Cargoes;
		foreach (var cargoEntryDto in cargoes)
		{
			totalCargoCount += cargoEntryDto.Count;
		}
		if (totalCargoCount <= 0)
		{
			return false;
		}
		// снапшот до Clear(): провал посреди перестройки не оставит
		// список в смешанном состоянии (часть маршрутизирована + fallback сверху)
		var snapshot = new List<Cargo>();
		foreach (object o in cargoList)
		{
			if (o is Cargo cargo)
			{
				snapshot.Add(cargo);
			}
		}
		cargoList.Clear();
		for (int cargoIndex = 0; cargoIndex < cargoes.Length; cargoIndex++)
		{
			var cargoEntry = cargoes[cargoIndex];
			var sourceBuilding = refs.SourceOf(cargoEntry, cargoIndex);
			var station = sourceBuilding as VehicleStation;
			var targetBuilding = refs.TargetOf(cargoEntry, cargoIndex);
			var targetStation = targetBuilding as VehicleStation;
			if (station == null || targetStation == null)
			{
				RestoreCargoSnapshot(cargoList, snapshot);
				return false;
			}
			var delayedRoute = LazyManager<CachedRoutePathfinder>.Current.GetDelayedRoute(cargoItem, station, targetStation);
			if (delayedRoute == null)
			{
				RestoreCargoSnapshot(cargoList, snapshot);
				return false;
			}
			int cargoesToAdd = Math.Min(cargoEntry.Count, capacity - cargoList.Count);
			for (int i = 0; i < cargoesToAdd; i++)
			{
				cargoList.Add(new Cargo(cargoItem, cargoEntry.SpawnTime)
				{
					Route = delayedRoute,
					RouteIndex = cargoEntry.RouteIndex
				});
			}
			if (cargoList.Count >= capacity)
			{
				break;
			}
		}
		return true;
	}

	/// <summary>Пассажиры и почта в вагонах: маршрут каждого и число.</summary>
	internal static IEnumerable<(CargoRoute Route, int Count)> TicketsInVehicles()
	{
		foreach (var vehicle in LazyManager<VehicleManager>.Current.GetAll().ToList())
		{
			foreach (var unit in vehicle.Units.ToList())
			{
				if (unit.Storage is ItemStorage storage && GetCargoesField()?.GetValue(storage) is List<Cargo> cargoes)
				{
					foreach (var cargo in cargoes)
					{
						yield return (cargo.Route, 1);
					}
				}
			}
		}
	}

	private static FieldInfo GetCargoesField()
	{
		return _cargoesField ??= typeof(ItemStorage).GetField("_cargoes",
			BindingFlags.Instance | BindingFlags.NonPublic);
	}

	// unit != null — передан из ApplyEntry; null (отложенный путь ApplyDeferredEntry) — резолвим сами
	private static void ApplyWear(StorageEntryDto entry, VehicleUnit unit = null)
	{
		if (entry.VehicleId == 0)
		{
			return;
		}
		try
		{
			unit ??= FindUnit(entry);
			if (unit != null)
			{
				if (VehicleUnitWearTimeProperty != null && VehicleUnitWearTimeProperty.CanWrite)
				{
					VehicleUnitWearTimeProperty.SetValue(unit, entry.WearTime, null);
				}
			}
		}
		catch (Exception ex)
		{
			// клиент: износ юнита отражением; следующий снимок перепишет
			MpLog.Swallowed("ProductionSync.ApplyWear", ex);
		}
	}

	private static VehicleUnit FindUnit(StorageEntryDto entry)
	{
		try
		{
			var trackUnit = LazyManager<TrackUnitManager>.Current.FindById(entry.VehicleId);
			var vehicle = trackUnit as Vehicle;
			if (vehicle != null)
			{
				var units = vehicle.Consist.Units;
				if (entry.UnitIndex >= 0 && entry.UnitIndex < units.Count)
				{
					return units[entry.UnitIndex];
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ProductionSync.FindUnit failed: {ex.Message}");
		}
		return null;
	}

	// Склад записи: у здания — StorageNetworkBuilding.Storage, у юнита — Storage юнита из FindUnit
	// (блок «машина→юнит» раньше дублировался здесь и в FindUnit). unit != null — передан из
	// ApplyEntry одним резолвом на запись; null (отложенный путь) — FindUnit резолвит сам
	private static Storage FindStorage(StorageEntryDto entry, VehicleUnit unit = null, StorageSnapshotRefs refs = default)
	{
		if (entry.Building != null)
		{
			var building = refs.EntryBuilding(entry);
			var storageBuilding = building as StorageNetworkBuilding;
			if (storageBuilding != null)
			{
				return storageBuilding.Storage;
			}
		}
		if (entry.VehicleId == 0)
		{
			return null;
		}
		unit ??= FindUnit(entry);
		return unit?.Storage;
	}

	private static void NoteApplyMismatch(string why)
	{
		try
		{
			MpLog.Error($"ProductionSync apply mismatch: {why}");
			// ресинк — только через общий троттл RequestProductionResync (5 с, unscaledTime):
			// собственное окно здесь, на Time.time, не видело окна дефер-пути — клиент слал
			// два общих ProductionResyncRequest за одно 5-с окно (на паузе Time.time стоит
			// и окна расходятся ещё сильнее), а хост-троттл (10 с) молча ронял каждый второй
			RequestProductionResync();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ProductionSync.NoteApplyMismatch failed: {ex.Message}");
		}
	}

	private static void ApplyPortAssignments(Building building, DeviceStateDto state)
	{
		try
		{
			var device = building as Device;
			if (device != null)
			{
				if (state.InputAssignments != null)
				{
					AlignAssignments(device, "_inputConnectionIndexes", state.InputAssignments);
				}
				if (state.OutputAssignments != null)
				{
					AlignAssignments(device, "_outputConnectionIndexes", state.OutputAssignments);
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyPortAssignments: {ex.Message}");
		}
	}

	private static void ApplyFilterState(Building building, int filterItemId)
	{
		try
		{
			Item filterItem = null;
			if (filterItemId != 0)
			{
				var items = Manager<AssetLibrary>.Current.GetAll<Item>();
				for (int i = 0; i < items.Count; i++)
				{
					if (items[i].AssetId == filterItemId)
					{
						filterItem = items[i];
						break;
					}
				}
				if (filterItem == null)
				{
					NoteApplyMismatch($"filter item {filterItemId} not found");
					return;
				}
			}
			var conveyorConnector = building as ConveyorConnector;
			if (conveyorConnector != null)
			{
				conveyorConnector.Filter = filterItem;
				return;
			}
			var conveyorFilter = building as ConveyorFilter;
			if (conveyorFilter != null)
			{
				conveyorFilter.Filter = filterItem;
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyFilterState: {ex.Message}");
		}
	}

	private static void AlignAssignments(Device device, string fieldName, int[] target)
	{
		try
		{
			var field = typeof(Device).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
			if (field == null
				|| field.GetValue(device) is not List<int> assignments
				|| target == null)
			{
				return;
			}
			if (assignments.Count != target.Length)
			{
				// рассинхрон числа портов: без репорта не виден и не лечится — полный
				// срез раз в 20с повторял бы то же молча (остальные ветки ниже репортят)
				NoteApplyMismatch(
					$"{device.GetType().Name}.{fieldName} length mismatch (cur={assignments.Count} tgt={target.Length})");
				return;
			}
			var currentAssignments = new List<int>(assignments);
			var targetAssignments = new List<int>(target);
			currentAssignments.Sort();
			targetAssignments.Sort();
			for (int i = 0; i < currentAssignments.Count; i++)
			{
				if (currentAssignments[i] != targetAssignments[i])
				{
					NoteApplyMismatch(
						$"{device.GetType().Name}.{fieldName} not a permutation (cur=[{string.Join(",", assignments)}] "
							+ $"tgt=[{string.Join(",", target)}])");
					return;
				}
			}
			currentAssignments = new List<int>(assignments);
			var spawnConnections = device.SpawnConnections;
			if (spawnConnections == null)
			{
				NoteApplyMismatch($"{device.GetType().Name}.{fieldName} has no SpawnConnections");
				return;
			}
			for (int i = 0; i < currentAssignments.Count; i++)
			{
				if (currentAssignments[i] != target[i])
				{
					int k;
					for (k = i + 1; k < currentAssignments.Count && currentAssignments[k] != target[i]; k++)
					{
					}
					if (k >= currentAssignments.Count)
					{
						NoteApplyMismatch($"{device.GetType().Name}.{fieldName} transposition target missing");
						break;
					}
					if (currentAssignments[i] >= spawnConnections.Length || currentAssignments[k] >= spawnConnections.Length)
					{
						NoteApplyMismatch($"{device.GetType().Name}.{fieldName} index beyond SpawnConnections");
						break;
					}
					device.SwapConnections(spawnConnections[currentAssignments[i]], spawnConnections[currentAssignments[k]]);
					int assigned = currentAssignments[i];
					currentAssignments[i] = currentAssignments[k];
					currentAssignments[k] = assigned;
				}
			}
		}
		catch (Exception ex)
		{
			NoteApplyMismatch($"{fieldName} threw: {ex.Message}");
		}
	}

	// Клиент: состояние производственных зданий от хоста — фильтры, шахты/лаборатории, устройства.
	public static void ApplyDevices(NetMessage msg)
	{
		if (msg.DeviceStates == null)
		{
			return;
		}
		ApplyingDeviceState = true;
		try
		{
			var deviceStates = msg.DeviceStates;
			// постройки всех записей — одним батч-проходом: на каждую запись шёл свой
			// поиск по всем зданиям мира
			var deviceReferences = new BuildingRefDto[deviceStates.Length];
			for (int deviceReferenceIndex = 0; deviceReferenceIndex < deviceStates.Length; deviceReferenceIndex++)
			{
				deviceReferences[deviceReferenceIndex] = deviceStates[deviceReferenceIndex]?.Building;
			}
			var deviceBuildings = BuildCapture.FindByRefs(deviceReferences);
			for (int deviceIndex = 0; deviceIndex < deviceStates.Length; deviceIndex++)
			{
				var deviceState = deviceStates[deviceIndex];
				try
				{
					var deviceBuilding = deviceBuildings[deviceIndex];
					if (deviceBuilding == null)
					{
						continue;
					}
					if (deviceBuilding is ConveyorConnector or ConveyorFilter)
					{
						ApplyFilterState(deviceBuilding, deviceState.FilterItemId);
						continue;
					}
					if (deviceBuilding is Mine or Lab)
					{
						ApplyMineLabState(deviceBuilding, deviceState);
						continue;
					}
					var device = deviceBuilding as Device;
					if (device != null)
					{
						ApplyDeviceState(device, deviceState);
					}
				}
				catch (Exception ex)
				{
					// часть полей могла примениться до сбоя — триггерим ресинк,
					// иначе устройство останется в смешанном состоянии
					MpLog.Error($"ApplyDevices failed: {ex.Message}");
					NoteApplyMismatch($"apply error: {ex.Message}");
				}
			}
		}
		finally
		{
			ApplyingDeviceState = false;
		}
	}

	// Устройство: включено/выключено, рецепт, прогресс и состояние цикла, буферы, назначение портов.
	private static void ApplyDeviceState(Device device, DeviceStateDto deviceStateDto)
	{
		device.IsEnabled = deviceStateDto.IsEnabled;
		if (deviceStateDto.RecipeId != 0)
		{
			object recipeValue = FindRecipe(deviceStateDto.RecipeId);
			var recipe = recipeValue as Recipe;
			int currentRecipeId = device.Recipe?.AssetId ?? 0;
			if (recipe != null && currentRecipeId != recipe.AssetId)
			{
				device.Recipe = recipe;
			}
			else if (recipe == null)
			{
				NoteApplyMismatch($"recipe {deviceStateDto.RecipeId} not found");
			}
		}
		else if (device.Recipe != null)
		{
			device.Recipe = null;
		}
		if (DeviceElapsedTimeField != null)
		{
			DeviceElapsedTimeField.SetValue(device, deviceStateDto.ElapsedTime);
		}
		// State приходит числом из сети: мусорному значению нет имени enum'а — не кастим
		// вслепую (как Behavior в RouteSync): неопределённая стадия не должна попадать в
		// _state/_updateState и в OnUpdateStateChanged. По образцу рецепта выше — репорт,
		// применяется остальное, от стадии не зависящее (буферы, порты)
		if (Enum.IsDefined(typeof(DeviceState), deviceStateDto.State))
		{
			var state = (DeviceState)deviceStateDto.State;
#if GAME_089
			bool flooded = false;
#else
			bool flooded = device.IsFlooded;
#endif
			if (DeviceStateField != null)
			{
				DeviceStateField.SetValue(device, state);
			}
			if (DeviceUpdateStateField != null)
			{
				// У затопленного устройства игра ставит _updateState=null, оставляя State=Working.
				DeviceUpdateStateField.SetValue(device, flooded ? null : (DeviceState?)state);
			}
			if (!flooded)
			{
				NotifyDeviceStateChanged(device, state);
			}
			KickDeviceAnimation(device, deviceStateDto.State, flooded);
		}
		else
		{
			NoteApplyMismatch($"device state {deviceStateDto.State} not defined");
		}
		ApplyBuffers(DeviceInputBuffersField, device, deviceStateDto.InputCounts);
		ApplyBuffers(DeviceOutputBuffersField, device, deviceStateDto.OutputCounts);
		ApplyPortAssignments(device, deviceStateDto);
	}

	// Состояние записано в поля напрямую, поэтому игровой обработчик смены состояния
	// (OnUpdateStateChanged) вызываем сами — только когда оно действительно сменилось.
	private static void NotifyDeviceStateChanged(Device device, DeviceState deviceState)
	{
		try
		{
			// первое наблюдение фиксируется как базовое: раньше словарь никогда не
			// заполнялся (на промахе previous := текущему) и OnUpdateStateChanged
			// не вызывался ни разу за сессию
			if (!Session.Current.LastDeviceStates.TryGetValue(device.Id, out var previousDeviceState))
			{
				Session.Current.LastDeviceStates[device.Id] = deviceState;
				TrimDeviceStatesCache();
				return;
			}
			if (previousDeviceState != deviceState)
			{
				var method = typeof(Device).GetMethod("OnUpdateStateChanged", BindingFlags.Instance | BindingFlags.NonPublic);
				if (method != null)
				{
					method.Invoke(device, new object[] { previousDeviceState, deviceState });
				}
				Session.Current.LastDeviceStates[device.Id] = deviceState;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ProductionSync.NotifyDeviceStateChanged failed: {ex.Message}");
		}
	}

	// Словарь растёт только на первых наблюдениях (демонтаж зданий из него не
	// вычищается), поэтому и трим зовётся только оттуда. Порог превышен —
	// выбрасываем записи без живого здания: полный Clear() сносил бы базу и живых
	// устройств, и реальная смена стадии через границу сброса проглатывалась бы
	// без OnUpdateStateChanged. Если после чистки записи остались — это живые
	// устройства (мегабаза), размер уже ограничен числом зданий мира.
	private static void TrimDeviceStatesCache()
	{
		if (Session.Current.LastDeviceStates.Count <= 10000)
		{
			return;
		}
		List<int> demolishedIds = null;
		var buildingManager = LazyManager<BuildingManager>.Current;
		foreach (var deviceId in Session.Current.LastDeviceStates.Keys)
		{
			if (buildingManager.FindById(deviceId) == null)
			{
				(demolishedIds ??= new List<int>()).Add(deviceId);
			}
		}
		if (demolishedIds == null)
		{
			return;
		}
		for (int i = 0; i < demolishedIds.Count; i++)
		{
			Session.Current.LastDeviceStates.Remove(demolishedIds[i]);
		}
	}

	private static void ApplyBuffers(FieldInfo field, Device device, int[] counts)
	{
		if (field == null || counts == null || field.GetValue(device) is not IList buffers)
		{
			return;
		}
		if (buffers.Count != counts.Length)
		{
			// рассинхрон числа буферов: без репорта не виден и не лечится — полный срез
			// раз в 20с повторял бы то же молча (тот же случай, что length mismatch
			// в AlignAssignments). Усечённо применять нельзя: число буферов следует
			// за рецептом, при другой длине счётчики лягут на чужие предметы
			NoteApplyMismatch(
				$"{device.GetType().Name}.{field.Name} length mismatch (cur={buffers.Count} tgt={counts.Length})");
			return;
		}
		for (int i = 0; i < buffers.Count; i++)
		{
			object building = buffers[i];
			if (building != null)
			{
				var method = building.GetType().GetMethod("SetItemsCount");
				if (method != null)
				{
					method.Invoke(building, new object[] { counts[i] });
				}
			}
		}
	}
}

// Постройки снимка складов, разрешённые одним батч-проходом по миру: здание каждой
// записи и станции её грузов (источник и приёмник — по две на группу). На каждую
// запись и на каждую пару станций шёл свой поиск по всем зданиям: полный снимок
// складов большого мира — тысячи проходов в кадре. default — вне батча (отложенные
// записи, склады юнитов): каждая ссылка ищется по одной, как раньше
internal readonly struct StorageSnapshotRefs
{
	private readonly Building[] _entryBuildings;

	private readonly Building[] _resolved;

	private readonly int[] _stationOffsets;

	private readonly int _index;

	private StorageSnapshotRefs(Building[] entryBuildings, Building[] resolved, int[] stationOffsets, int index)
	{
		_entryBuildings = entryBuildings;
		_resolved = resolved;
		_stationOffsets = stationOffsets;
		_index = index;
	}

	// Собирает ссылки всего снимка — по порядку: здание записи, затем станции её
	// грузов — и разрешает их одним вызовом
	internal static StorageSnapshotRefs BatchOf(StorageEntryDto[] snapshot)
	{
		var references = new List<BuildingRefDto>();
		var entryPositions = new int[snapshot.Length];
		var stationOffsets = new int[snapshot.Length];
		for (int i = 0; i < snapshot.Length; i++)
		{
			entryPositions[i] = references.Count;
			references.Add(snapshot[i]?.Building);
			stationOffsets[i] = references.Count;
			var cargoes = snapshot[i]?.Cargoes;
			if (cargoes == null)
			{
				continue;
			}
			for (int cargoIndex = 0; cargoIndex < cargoes.Length; cargoIndex++)
			{
				references.Add(cargoes[cargoIndex]?.SourceStation);
				references.Add(cargoes[cargoIndex]?.TargetStation);
			}
		}
		var resolved = BuildCapture.FindByRefs(references);
		var entryBuildings = new Building[snapshot.Length];
		for (int i = 0; i < snapshot.Length; i++)
		{
			entryBuildings[i] = resolved[entryPositions[i]];
		}
		return new StorageSnapshotRefs(entryBuildings, resolved, stationOffsets, -1);
	}

	// Ссылки одной записи снимка
	internal StorageSnapshotRefs For(int entryIndex)
	{
		return new StorageSnapshotRefs(_entryBuildings, _resolved, _stationOffsets, entryIndex);
	}

	// Здание записи: из батча, а вне его — поиск по миру
	internal Building EntryBuilding(StorageEntryDto entry)
	{
		if (_entryBuildings != null)
		{
			return _entryBuildings[_index];
		}
		return entry.Building != null ? BuildCapture.FindByRef(entry.Building) : null;
	}

	internal Building SourceOf(CargoEntryDto cargo, int cargoIndex)
	{
		return _resolved != null
			? _resolved[_stationOffsets[_index] + 2 * cargoIndex]
			: BuildCapture.FindByRef(cargo.SourceStation);
	}

	internal Building TargetOf(CargoEntryDto cargo, int cargoIndex)
	{
		return _resolved != null
			? _resolved[_stationOffsets[_index] + 2 * cargoIndex + 1]
			: BuildCapture.FindByRef(cargo.TargetStation);
	}
}
