using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Storages;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

// Вагоны: отложенные склады до спавна, запросы ресинка, восстановление хранилищ.
public partial class ProductionSync
{
	private static float _lastDeferredAttempt;

	private static readonly HashSet<int> _failedRestoreTargets = new();

	private static readonly Dictionary<string, int> DeferredRetryCounts = new();

	private static readonly Dictionary<string, float> _deferredFirstSeenAt = new();

	private static float _lastResyncRequest;

	private static readonly Dictionary<int, float> _lastVehicleResyncAt = new();

	// момент первой откладки складов машины: машины, не заспавнившиеся на клиенте
	// (проданы/удалены до спавна), иначе держали бы свою очередь до конца сессии
	private static readonly Dictionary<int, float> _pendingVehicleSeenAt = new();

	// мир, к которому относятся отложенные записи: здания/машины разных миров
	// совпадают по координатам и id, поэтому хвосты прошлого мира нельзя
	// продолжать в новом (ре-хостинг, вход к другому хосту). Слот AppDomain,
	// а не static-поле — по образцу MultiplayerState.WorldInstanceId (инвариант 9)
	private static string DeferredWorldId
	{
		get => SharedState.Get<string>("VTMP.ProdDeferredWorldId");
		set => SharedState.Set("VTMP.ProdDeferredWorldId", value);
	}

	private static float _lastPendingVehiclePrune;

	public void ForgetVehicle(int vehicleId)
	{
		try
		{
			// ключи ХОСТ-кэша _lastStorages (Host.cs: "V:{id}:{unit}", "B:{id}", верхний
			// регистр). Клиентская очередь деферов именуется заведомо иначе — "dv:"/"db:"
			// (DeferredKey): отличие не только регистром, иначе унификация регистра
			// при правке любого из мест молча смешала бы два пространства
			string keyPrefix = $"V:{vehicleId}:";
			List<string> toRemove = null;
			foreach (var lastStorage in _lastStorages)
			{
				if (lastStorage.Key.StartsWith(keyPrefix, StringComparison.Ordinal))
				{
					toRemove ??= new List<string>();
					toRemove.Add(lastStorage.Key);
				}
			}
			if (toRemove == null)
			{
				return;
			}
			foreach (string staleKey in toRemove)
			{
				_lastStorages.Remove(staleKey);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ForgetVehicle failed: {ex.Message}");
		}
	}

	public static void ApplyPendingForVehicle(int vehicleId)
	{
		try
		{
			_pendingVehicleSeenAt.Remove(vehicleId);
			if (!_pendingByVehicle.TryGetValue(vehicleId, out var pending))
			{
				return;
			}
			_pendingByVehicle.Remove(vehicleId);
			foreach (var storage in pending)
			{
				ApplyEntry(storage);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyPendingForVehicle failed: {ex.Message}");
		}
	}

	// Ключ клиентской очереди деферов. Префикс "d" (deferred) отделяет пространство
	// от хост-кэша _lastStorages ("V:{id}:{unit}", "B:{id}" — Host.cs, верхний регистр):
	// отличие не только регистром первого символа (F2), иначе унификация регистра
	// при правке любого из мест молча смешала бы словари
	private static string DeferredKey(StorageEntryDto entry)
	{
		if (entry.Building != null)
		{
			return $"db:{entry.Building.AssetId}@{entry.Building.X},{entry.Building.Y},{entry.Building.Z},r{entry.Building.Rotation}";
		}
		return $"dv:{entry.VehicleId}:{entry.UnitIndex}";
	}

	private static Storage TryRestoreStorage(StorageNetworkBuilding building, StorageEntryDto entry)
	{
		try
		{
			if (entry.StorageTargetId == 0)
			{
				return null;
			}
			// SharedData хранилища лежит в StorageManager по паре (id коллекции .storages, предмет):
			// sharedData.AssetId — id КОЛЛЕКЦИИ, общий для всех предметов склада, а не отдельного
			// ассета библиотеки. Поиск в AssetLibrary.GetAll<StorageSharedData>() ничего не находил,
			// и склад клиента (3/120 при реальных 60) никогда не восстанавливался.
			StorageSharedData sharedData = null;
			if (entry.ItemId != 0
				&& LazyManager<StorageManager>.Current.TryGetStorage(
					new StorageAssetId(entry.StorageTargetId, entry.ItemId), out var templateStorage))
			{
				sharedData = templateStorage?.SharedData;
			}
			if (sharedData == null)
			{
				if (!_failedRestoreTargets.Contains(entry.StorageTargetId))
				{
					_failedRestoreTargets.Add(entry.StorageTargetId);
					MpLog.Error($"PROD-STORAGE restore: SharedData {entry.StorageTargetId} not found");
				}
				return null;
			}
			var itemStorage = new ItemStorage
			{
				SharedData = sharedData
			};
			StorageHelper_Set_Patch.Applying = true;
			try
			{
				StorageHelper.Set(building, true, itemStorage);
			}
			finally
			{
				StorageHelper_Set_Patch.Applying = false;
			}
			MpLog.Info(
				$"PROD-STORAGE restore: created storage target={entry.StorageTargetId} item={entry.ItemId} capacity={sharedData.Capacity}");
			return building.Storage;
		}
		catch (Exception ex)
		{
			MpLog.Error($"TryRestoreStorage failed: {ex.Message}");
			return null;
		}
	}

	public static void ApplyDeferredStorageEntries()
	{
		// Очередь отложенных записей — клиентский механизм (заполняется только из
		// клиентских применений снимка) и имеет смысл только внутри той сессии,
		// которая её наполнила: записи адресованы зданиям/машинам того мира.
		// Хвосты прошлой сессии переживают её конец в статике и применялись бы
		// в авторитарный/чужой мир (ре-хостинг, вход к другому хосту), снося свежие
		// данные сейва устаревшими записями — первый же тик новой сессии их отбрасывает
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			if (DeferredStorageEntries.Count != 0 || _pendingByVehicle.Count != 0)
			{
				ClearDeferredStorageEntries();
				MpLog.Info("PROD-STORAGE: отложенные записи отброшены вне клиентской сессии (хвост прошлой сессии)");
			}
			return;
		}
		// мир сменился (ре-хостинг, вход к другому хосту) — записи адресованы
		// зданиям/машинам прошлого мира и в новом продолжаться не могут
		string worldId = MultiplayerState.WorldInstanceId;
		if ((DeferredStorageEntries.Count != 0 || _pendingByVehicle.Count != 0) && DeferredWorldId != worldId)
		{
			ClearDeferredStorageEntries();
			MpLog.Info("PROD-STORAGE: отложенные записи прошлого мира отброшены");
		}
		float now = Time.unscaledTime;
		if (DeferredStorageEntries.Count != 0)
		{
			if (now - _lastDeferredAttempt >= 2f)
			{
				_lastDeferredAttempt = now;
				TryApplyDeferred(null);
			}
		}
		PruneStalePendingVehicles(now);
	}

	// Отложенные до спавна склады машин, не заспавнившихся на клиенте (проданы до
	// спавна и т.п.), чистятся по 60-с окну — тем же, что и give-up дефер-записей
	// машин в TryApplyDeferred. Заспавнившаяся позже машина получит состояние
	// складов регулярным полным срезом (раз в 20с).
	private static void PruneStalePendingVehicles(float now)
	{
		if (_pendingByVehicle.Count == 0 || now - _lastPendingVehiclePrune < 2f)
		{
			return;
		}
		_lastPendingVehiclePrune = now;
		List<int> spawnedVehicles = null;
		List<int> staleVehicles = null;
		foreach (var pendingVehicle in _pendingByVehicle)
		{
			if (VehicleSync.FindByIdSafe(pendingVehicle.Key) != null)
			{
				// Машина найдена, а очередь при ней ещё есть: спавн-хук
				// (VehicleSync.Client) дренирует синхронно в момент спавна, так
				// что ждать его здесь уже поздно — он либо не дошёл до дренажа
				// (сбой спавна при зарегистрированном юните), либо машина стала
				// видимой без нового спавна. Раньше ветка лишь снимала seenAt и
				// срок 60с не истекал никогда — очередь жила до конца сессии.
				// Теперь prune сам становится запасным дренажом (тем же
				// ApplyPendingForVehicle; seenAt он снимет сам)
				(spawnedVehicles ??= new List<int>()).Add(pendingVehicle.Key);
				continue;
			}
			if (!_pendingVehicleSeenAt.TryGetValue(pendingVehicle.Key, out var seenAt))
			{
				_pendingVehicleSeenAt[pendingVehicle.Key] = now;
				continue;
			}
			if (now - seenAt > 60f)
			{
				(staleVehicles ??= new List<int>()).Add(pendingVehicle.Key);
			}
		}
		// дренаж — только после enumerate: ApplyPendingForVehicle вынимает запись из _pendingByVehicle
		if (spawnedVehicles != null)
		{
			foreach (int spawnedVehicle in spawnedVehicles)
			{
				MpLog.Info($"PROD-STORAGE: отложенные склады машины {spawnedVehicle} применены prune-дренажем (спавн-хук не пришёл)");
				ApplyPendingForVehicle(spawnedVehicle);
			}
		}
		if (staleVehicles == null)
		{
			return;
		}
		foreach (int staleVehicle in staleVehicles)
		{
			_pendingByVehicle.Remove(staleVehicle);
			_pendingVehicleSeenAt.Remove(staleVehicle);
			MpLog.Info($"PROD-STORAGE: отложенные склады машины {staleVehicle} отброшены — не заспавнилась за 60с");
		}
	}

	public static void OnVehicleSpawned(int vehicleId)
	{
		if (DeferredStorageEntries.Count != 0)
		{
			TryApplyDeferred($"dv:{vehicleId}:");
		}
	}

	// Повторная попытка применить отложенные записи складов (keyPrefix — только записи с таким
	// началом ключа, null — все). Запись машины ждёт до 60 с, запись здания — 20 попыток; дальше
	// она выбрасывается и запрашивается ресинк.
	private static void TryApplyDeferred(string keyPrefix)
	{
		var snapshot = new List<KeyValuePair<string, StorageEntryDto>>(DeferredStorageEntries);
		int appliedCount = 0;
		foreach (var pair in snapshot)
		{
			string key = pair.Key;
			if (keyPrefix != null && !key.StartsWith(keyPrefix, StringComparison.Ordinal))
			{
				continue;
			}
			var storage = pair.Value;
			if (keyPrefix != null)
			{
				DeferredRetryCounts.Remove(key);
			}
			DeferredRetryCounts.TryGetValue(key, out var attempts);
			bool isVehicleEntry = storage.VehicleId != 0;
			bool giveUp;
			if (isVehicleEntry)
			{
				if (!_deferredFirstSeenAt.TryGetValue(key, out var firstSeenAt))
				{
					firstSeenAt = Time.unscaledTime;
					_deferredFirstSeenAt[key] = firstSeenAt;
				}
				giveUp = Time.unscaledTime - firstSeenAt > 60f;
			}
			else
			{
				// было 5: после входа здание гостя приходит из очереди журнала с задержкой в десятки секунд,
				// а снимки склада — раньше него (плейтест 15.10: «giving up after 5 attempts» у обоих месторождений)
				giveUp = attempts >= 20;
			}
			if (giveUp)
			{
				GiveUpOnDeferred(key, storage, attempts, isVehicleEntry);
				continue;
			}
			DeferredRetryCounts[key] = attempts + 1;
			try
			{
				if (ApplyDeferredEntry(key, storage))
				{
					appliedCount++;
				}
			}
			catch (Exception ex)
			{
				MpLog.Error($"ApplyDeferred({key}): {ex.Message}");
			}
		}
		if (appliedCount > 0)
		{
			MpLog.Info($"PROD-STORAGE deferred: applied {appliedCount}, remaining {DeferredStorageEntries.Count}");
		}
	}

	private static void GiveUpOnDeferred(string key, StorageEntryDto entry, int attempts, bool isVehicleEntry)
	{
		string storageOwner = entry.Building != null
			? $"{entry.Building.AssetId}@{entry.Building.X},{entry.Building.Y},{entry.Building.Z}"
				: $"dv:{entry.VehicleId}:{entry.UnitIndex}";
		MpLog.Error(
			$"PROD-STORAGE deferred: giving up on {key}{(isVehicleEntry ? " after 60s" : $" after {attempts} attempts")} "
				+ $"(target={entry.StorageTargetId} item={entry.ItemId} count={entry.Count} bldg={storageOwner})");
		int vehicleId = entry.VehicleId;
		DeferredStorageEntries.Remove(key);
		DeferredRetryCounts.Remove(key);
		_deferredFirstSeenAt.Remove(key);
		if (isVehicleEntry)
		{
			RequestVehicleResync(vehicleId);
		}
		else if (entry.Building != null)
		{
			// building-storage запись: эквивалент точечного ресинка, иначе
			// расхождение состава хранения живёт до общего ресинка
			NoteApplyMismatch(
				$"deferred storage gave up: bldg {entry.Building.AssetId}@{entry.Building.X},{entry.Building.Y},{entry.Building.Z}");
		}
	}

	// true = запись применена. false = склада всё ещё нет (запись остаётся ждать) либо запись
	// несовместима со складом и выброшена.
	private static bool ApplyDeferredEntry(string key, StorageEntryDto entry)
	{
		var storage = FindStorage(entry);
		if (storage == null && entry.Building != null)
		{
			var building = BuildCapture.FindByRef(entry.Building);
			var storageBuilding = building as StorageNetworkBuilding;
			if (storageBuilding != null && storageBuilding.Storage == null)
			{
				storage = TryRestoreStorage(storageBuilding, entry);
			}
		}
		if (storage == null)
		{
			return false;
		}
		var itemStorage = storage as ItemStorage;
		if (itemStorage == null)
		{
			MpLog.Error($"ApplyDeferred({key}): storage is not ItemStorage ({storage.GetType().Name})");
			ForgetDeferredEntry(key);
			return false;
		}
		var cargoItem = itemStorage.Item;
		int storedItemId = cargoItem?.AssetId ?? 0;
		if (entry.ItemId != 0 && storedItemId != 0 && entry.ItemId != storedItemId)
		{
			// Склад успел локально сменить предмет (авто-рефит клиента), а запись — последнее
			// известное состояние хоста: перестраиваем склад тем же RefitIfChanged, что и
			// прямое применение (ApplyEntry), вместо выброса записи — выброс без ресинка
			// оставлял бы чужой предмет до полного среза хоста (до ~20с)
			if (RefitIfChanged(entry, itemStorage, entry.VehicleId != 0 ? FindUnit(entry) : null))
			{
				ApplyWear(entry);
				ForgetDeferredEntry(key);
				return true;
			}
			// false здесь возможен только при StorageTargetId == 0: шаблона для перестройки
			// нет, применить запись нельзя. Выбрасываем и просим ресинк, как при give-up
			// (GiveUpOnDeferred): иначе расхождение состава живёт до общего ресинка
			MpLog.Error($"ApplyDeferred({key}): item mismatch entry={entry.ItemId} storage={storedItemId}");
			ForgetDeferredEntry(key);
			if (entry.VehicleId != 0)
			{
				RequestVehicleResync(entry.VehicleId);
			}
			else if (entry.Building != null)
			{
				NoteApplyMismatch(
					$"deferred storage item mismatch: bldg {entry.Building.AssetId}@{entry.Building.X},{entry.Building.Y},{entry.Building.Z}");
			}
			return false;
		}
		ApplyItemStorageContents(itemStorage, entry, storage.Capacity);
		ApplyWear(entry);
		ForgetDeferredEntry(key);
		return true;
	}

	// Забывая запись, забываем и её метку первого появления: иначе повторный дефер
	// того же ключа получал мгновенный give-up по протухшей метке вместо 60-с окна
	private static void ForgetDeferredEntry(string key)
	{
		DeferredStorageEntries.Remove(key);
		DeferredRetryCounts.Remove(key);
		_deferredFirstSeenAt.Remove(key);
	}

	public static void ClearDeferredStorageEntries()
	{
		DeferredStorageEntries.Clear();
		DeferredRetryCounts.Clear();
		_deferredFirstSeenAt.Clear();
		_failedRestoreTargets.Clear();
		_pendingByVehicle.Clear();
		// bookkeeping отложенных машин тоже сессионный: без чистки метка seenAt
		// прошлого мира переживает Deinitialize и даёт новому миру мгновенный 60-с prune
		_pendingVehicleSeenAt.Clear();
		// маркер мира очереди: следующая отложенная запись зафиксирует его заново
		DeferredWorldId = null;
	}

	// Полный сброс статического состояния сессии (инвариант 5): вызывается из
	// ModEntry.ResetStaticSessionState при LeaveSession/HandleHostDisconnected/
	// EndHosting/смене мира клиентом. Отличается от ClearDeferredStorageEntries
	// (только очередь деферов, путь Deinitialize) тем, что чистит и остальную
	// сессионную статику: кэш состояний устройств (id зданий разных миров
	// совпадают), троттлы ресинков и метки времени.
	public static void ResetSessionState()
	{
		ClearDeferredStorageEntries();
		_lastDeviceStates.Clear();
		_lastVehicleResyncAt.Clear();
		_lastResyncRequest = 0f;
		_lastDeferredAttempt = 0f;
		_lastPendingVehiclePrune = 0f;
	}

	private static void RequestProductionResync(int vehicleId = 0, bool targeted = false)
	{
		try
		{
			float now = Time.unscaledTime;
			// точечный запрос уже прошёл свой per-vehicle троттл (10 с) и не ждёт
			// общий (5 с): глобальное окно постоянно обновляется дефер-путём, и склад
			// машины оставался рассинхронизированным до изменения состояния на хосте
			if (targeted || now - _lastResyncRequest >= 5f)
			{
				_lastResyncRequest = now;
				var net = ModEntry.Net;
				if (net != null && net.IsActive && !net.IsHost)
				{
					net.SendToHost(MpJson.Serialize(new NetMessage
					{
						Type = MsgType.ProductionResyncRequest,
						VehicleId = vehicleId
					}));
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ProductionSync.RequestProductionResync failed: {ex.Message}");
		}
	}

	private static void RequestVehicleResync(int vehicleId)
	{
		if (vehicleId == 0)
		{
			return;
		}
		try
		{
			float now = Time.unscaledTime;
			if (!_lastVehicleResyncAt.TryGetValue(vehicleId, out var lastAt) || now - lastAt >= 10f)
			{
				_lastVehicleResyncAt[vehicleId] = now;
				MpLog.Info($"PROD-STORAGE: точечный ресинк машины {vehicleId} (запись сдалась)");
				RequestProductionResync(vehicleId, targeted: true);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ProductionSync.RequestVehicleResync failed: {ex.Message}");
		}
	}
}
