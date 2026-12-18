using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Researches;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoonMP.Net;

using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Захват на хосте: CollectChanges (склады/устройства/износ/фильтры), снапшоты, бродкаст строений и устройств.
public partial class ProductionSync
{
	private float _lastSend;

	private readonly Dictionary<string, DeviceStateDto> _lastDevices = new();

	private readonly List<StorageEntryDto> _storageBatch = new();

	private readonly List<DeviceStateDto> _deviceBatch = new();

	private readonly HashSet<string> _touchedKeys = new();

	/// <summary>Зоны пиров текущего такта (ключ + центр камеры + квадрат радиуса):
	/// один проход UpdateHost заполняет список и переиспользует его в цикле
	/// пер-пирной рассылки — без аллокации списка пиров и повторных TryGetZone.</summary>
	private readonly List<(int PeerKey, Vector3 Cam, float RadiusSq)> _peerZones = new();

	public void UpdateHost(NetSession net)
	{
		if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience() || Time.unscaledTime - _lastSend < IntervalSeconds)
		{
			return;
		}
		_lastSend = Time.unscaledTime;
		// замер нагрузки: время одного такта захвата+рассылки (максимум и среднее по
		// скользящему окну 20с, см. NoteUpdateHostMs), одна строка PROD-DIAG в лог раз в 30с
		var diagWatch = Stopwatch.StartNew();
		try
		{
			// полный такт раз в 20с — это полный СРЕЗ, а не дельта
			// текущего тика: запись, выпавшая из зоны пира при прошлом изменении,
			// иначе не доставлялась ему никогда (общий кэш уже продвинулся). Кэш при
			// полном срезе пишется теми же значениями — регулярные дельты не ломаются.
			bool fullTick = Time.unscaledTime - _lastFullZoneSend >= 20f;
			if (fullTick)
			{
				_lastFullZoneSend = Time.unscaledTime;
			}
			CollectChanges(fullCapture: fullTick);
			NoteDiagTick(fullTick, _storageBatch.Count, _deviceBatch.Count);
			// одна посылка на тик (раньше два broadcast'а); MpJson — компактная сериализация.
			// ИНТЕРЕС-ЗОНЫ: здание-записи фильтруются per-peer по зоне камеры
			// (радиус от зума, как у потока позиций); записи юнитов машин (wear) всегда
			// всем — их немного и их «зона» ездит с машиной. Полный такт (=полный срез)
			// рассылается всем без фильтрации. Камера неизвестна → полный набор этому пиру.
			if (_storageBatch.Count > 0 || _deviceBatch.Count > 0)
			{
				// зоны пиров считаются ОДНИМ проходом и сохраняются в _peerZones:
				// тот же результат нужен и проверке anyFull, и циклу рассылки, а в
				// пределах такта TryGetZone детерминирован (камеры обновляются
				// inbox'ом главного потока) — второй проход был бы повтором.
				bool anyFull = fullTick || !MpSettings.Data.HostInterestMgmt;
				if (!anyFull)
				{
					_peerZones.Clear();
					foreach (var peerObject in NetSession.PeerObjects)
					{
						if (TryGetZone(peerObject.Key, out var cam, out var radiusSq))
						{
							_peerZones.Add((peerObject.Key, cam, radiusSq));
						}
						else
						{
							anyFull = true;
							break;
						}
					}
				}
				if (anyFull || _deviceBatch.Count + _storageBatch.Count <= 8)
				{
					// полный такт = полный СРЕЗ: на большом мире
					// один кадр превысил бы SNS-лимит 512КБ (k_EResultInvalidParam →
					// DisconnectPeer всех разом). Режем и срез, и крупные дельты
					// на кадры по BatchChunkSize записей.
					BroadcastBatchChunked(net);
				}
				else
				{
					// сюда попадают только пиры с известной зоной: пир без зоны
					// выше переключил бы такт на общий бродкаст (anyFull)
					for (int z = 0; z < _peerZones.Count; z++)
					{
						var zone = _peerZones[z];
						List<StorageEntryDto> storages = null;
						List<DeviceStateDto> devices = null;
						for (int s = 0; s < _storageBatch.Count; s++)
						{
							if (StorageEntryNearZone(_storageBatch[s], zone.Cam, zone.RadiusSq))
							{
								storages ??= new List<StorageEntryDto>();
								storages.Add(_storageBatch[s]);
							}
						}
						for (int d = 0; d < _deviceBatch.Count; d++)
						{
							if (DeviceEntryNearZone(_deviceBatch[d], zone.Cam, zone.RadiusSq))
							{
								devices ??= new List<DeviceStateDto>();
								devices.Add(_deviceBatch[d]);
							}
						}
						if ((storages == null || storages.Count == 0) && (devices == null || devices.Count == 0))
						{
							continue;
						}
						var zoneMessage = MpJson.Serialize(new NetMessage
						{
							Type = (devices != null && devices.Count > 0) ? MsgType.DeviceStatesSync : MsgType.StorageSnapshot,
							StorageSnapshot = (storages != null && storages.Count > 0) ? storages.ToArray() : null,
							DeviceStates = (devices != null && devices.Count > 0) ? devices.ToArray() : null,
							WorldInstanceId = MultiplayerState.WorldInstanceId,
							CaptureSeq = StaleGuard.NextOutgoing()
						});
						NoteDiagSent((devices != null && devices.Count > 0) ? MsgType.DeviceStatesSync : MsgType.StorageSnapshot, zoneMessage);
						NetSession.SendToPeerKeyLow(zone.PeerKey, zoneMessage);
					}
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ProductionSync.UpdateHost failed: {ex.Message}");
		}
		finally
		{
			NoteUpdateHostMs(diagWatch.Elapsed.TotalMilliseconds);
			FlushDiagLog();
		}
	}

	private float _lastFullZoneSend;

	/// <summary> предел записей в одном кадре среза: на большом
	/// мире цельный кадр бил SNS-лимит ~512КБ — кик всех пиров разом.</summary>
	private const int BatchChunkSize = 256;

	private void BroadcastBatchChunked(NetSession net)
	{
		for (int s = 0; s < _storageBatch.Count; s += BatchChunkSize)
		{
			int count = Math.Min(BatchChunkSize, _storageBatch.Count - s);
			var chunk = MpJson.Serialize(new NetMessage
			{
				Type = MsgType.StorageSnapshot,
				StorageSnapshot = _storageBatch.GetRange(s, count).ToArray(),
				WorldInstanceId = MultiplayerState.WorldInstanceId,
				CaptureSeq = StaleGuard.NextOutgoing()
			});
			NoteDiagSent(MsgType.StorageSnapshot, chunk);
			net.BroadcastLow(chunk);
		}
		for (int d = 0; d < _deviceBatch.Count; d += BatchChunkSize)
		{
			int chunkSize = Math.Min(BatchChunkSize, _deviceBatch.Count - d);
			var chunk = MpJson.Serialize(new NetMessage
			{
				Type = MsgType.DeviceStatesSync,
				DeviceStates = _deviceBatch.GetRange(d, chunkSize).ToArray(),
				WorldInstanceId = MultiplayerState.WorldInstanceId,
				CaptureSeq = StaleGuard.NextOutgoing()
			});
			NoteDiagSent(MsgType.DeviceStatesSync, chunk);
			net.BroadcastLow(chunk);
		}
	}

	// ── диагностика нагрузки (ProductionSync.Host) ─────────────────────────────
	// Поля экземпляра (не static): обнуляются вместе с ProductionSync на новой загрузке
	// мира. Протокол не меняют: только счёт и одна строка PROD-DIAG в лог раз в 30с.

	// начало текущего окна замера UpdateHost (20с); -1 — окно ещё не начато
	private float _diagWinStart = -1f;

	// сумма/максимум/число тактов текущего окна
	private double _diagWinSumMs;

	private double _diagWinMaxMs;

	private int _diagWinCount;

	// завершённое окно 20с — его числа печатает строка PROD-DIAG (окно закрывается
	// первым тактом после двадцати секунд, поэтому в строке всегда полное окно)
	private double _diagLastSumMs;

	private double _diagLastMaxMs;

	private int _diagLastCount;

	private bool _diagLastValid;

	private float _diagLastLogAt = -1f;

	// байты и сообщения рассылки по типам; сообщение с двумя срезками считается по Type
	private long _diagStorageBytes;

	private long _diagDeviceBytes;

	private long _diagStorageMsgs;

	private long _diagDeviceMsgs;

	// размер последнего полного среза (такта раз в 20с) и самый большой батч за окно
	private int _diagFullStorage;

	private int _diagFullDevices;

	private int _diagBatchMax;

	private void NoteDiagTick(bool fullTick, int storageCount, int deviceCount)
	{
		int batch = storageCount + deviceCount;
		if (batch > _diagBatchMax)
		{
			_diagBatchMax = batch;
		}
		if (fullTick)
		{
			_diagFullStorage = storageCount;
			_diagFullDevices = deviceCount;
		}
	}

	private void NoteUpdateHostMs(double ms)
	{
		float now = Time.unscaledTime;
		if (_diagWinStart < 0f)
		{
			_diagWinStart = now;
		}
		if (now - _diagWinStart >= 20f)
		{
			// окно закрыто: его числа уходят в PROD-DIAG ближайшего лога
			_diagLastSumMs = _diagWinSumMs;
			_diagLastMaxMs = _diagWinMaxMs;
			_diagLastCount = _diagWinCount;
			_diagLastValid = _diagWinCount > 0;
			_diagWinSumMs = 0;
			_diagWinMaxMs = 0;
			_diagWinCount = 0;
			_diagWinStart = now;
		}
		_diagWinSumMs += ms;
		if (ms > _diagWinMaxMs)
		{
			_diagWinMaxMs = ms;
		}
		_diagWinCount++;
	}

	private void NoteDiagSent(MsgType type, string json)
	{
		int bytes = System.Text.Encoding.UTF8.GetByteCount(json);
		if (type == MsgType.StorageSnapshot)
		{
			_diagStorageBytes += bytes;
			_diagStorageMsgs++;
		}
		else if (type == MsgType.DeviceStatesSync)
		{
			_diagDeviceBytes += bytes;
			_diagDeviceMsgs++;
		}
	}

	private void FlushDiagLog()
	{
		float now = Time.unscaledTime;
		if (_diagLastLogAt < 0f)
		{
			_diagLastLogAt = now;
		}
		if (now - _diagLastLogAt < 30f)
		{
			return;
		}
		float window = now - _diagLastLogAt;
		_diagLastLogAt = now;
		string windowText = _diagLastValid
			? $"avg={_diagLastSumMs / _diagLastCount:0.0}ms max={_diagLastMaxMs:0.0}ms n={_diagLastCount} за окно 20с"
			: "нет тактов в окне 20с";
		MpLog.Info($"PROD-DIAG: UpdateHost {windowText} | полный срез: storage={_diagFullStorage} devices={_diagFullDevices} "
			+ $"| батч max={_diagBatchMax} | storage: {_diagStorageBytes / window:0} B/s, {_diagStorageMsgs / window:0.0} msg/s "
			+ $"(накоплено {_diagStorageBytes} B / {_diagStorageMsgs} сообщ. с прошлой строки) "
			+ $"| devices: {_diagDeviceBytes / window:0} B/s, {_diagDeviceMsgs / window:0.0} msg/s "
			+ $"(накоплено {_diagDeviceBytes} B / {_diagDeviceMsgs} сообщ.)");
		_diagStorageBytes = 0;
		_diagDeviceBytes = 0;
		_diagStorageMsgs = 0;
		_diagDeviceMsgs = 0;
		_diagFullStorage = 0;
		_diagFullDevices = 0;
		_diagBatchMax = 0;
		_diagLastValid = false;
	}

	/// <summary>Режим захвата: полный срез (полный такт/адресный снимок) вместо дельты.</summary>
	private bool _fullCapture;

	/// <summary>Писать ли кэш дедупликации (false — адресный снимок мимо кэша).</summary>
	private bool _cacheUpdate = true;

	/// <summary>Зона камеры пира: центр + квадрат радиуса (радиус от зума, как у
	/// потока позиций: 450·dist/150, кламп 150..1200). false — камера неизвестна
	/// или интерес выключен → пиру уходит полный батч.</summary>
	private static bool TryGetZone(int peerKey, out Vector3 cam, out float radiusSq)
	{
		cam = default;
		radiusSq = 0f;
		try
		{
			if (!MpSettings.Data.HostInterestMgmt)
			{
				return false;
			}
			int playerId = PlayerRegistry.PlayerIdOfPeer(peerKey);
			if (!CursorSync.TryGetPlayerCameraPosition(playerId, out cam, out _, out float camDist))
			{
				return false;
			}
			float radius = camDist > 0f ? Mathf.Clamp(450f * (camDist / 150f), 150f, 1200f) : 450f;
			radiusSq = radius * radius;
			return true;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ProductionSync.TryGetZone", swallowed);
			return false;
		}
	}

	/// <summary>Запись склада в зоне? Юниты машин — всегда true (их «зона» ездит
	/// с машиной, отфильтровывать по позиции здания нельзя).</summary>
	private static bool StorageEntryNearZone(StorageEntryDto entry, Vector3 cam, float radiusSq)
	{
		try
		{
			if (entry == null)
			{
				return false;
			}
			if (entry.VehicleId != 0)
			{
				return true;
			}
			if (entry.Building == null)
			{
				return true;
			}
			float dx = entry.Building.X - cam.x;
			float dz = entry.Building.Z - cam.z;
			return dx * dx + dz * dz <= radiusSq;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ProductionSync.StorageEntryNearZone", swallowed);
			return true;
		}
	}

	private static bool DeviceEntryNearZone(DeviceStateDto entry, Vector3 cam, float radiusSq)
	{
		try
		{
			if (entry == null)
			{
				return false;
			}
			if (entry.Building == null)
			{
				return true;
			}
			float dx = entry.Building.X - cam.x;
			float dz = entry.Building.Z - cam.z;
			return dx * dx + dz * dz <= radiusSq;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ProductionSync.DeviceEntryNearZone", swallowed);
			return true;
		}
	}

	// Хост: собрать в _storageBatch / _deviceBatch всё изменившееся с прошлого раза
	// (fullCapture — всё подряд) по производственным зданиям и грузовым единицам машин.
	private void CollectChanges(bool fullCapture = false, bool updateCache = true)
	{
		_fullCapture = fullCapture;
		_cacheUpdate = updateCache;
		_storageBatch.Clear();
		_deviceBatch.Clear();
		_touchedKeys.Clear();
		CollectBuildings();
		CollectVehicleUnits();
		ForgetUntouchedStorages();
	}

	private void CollectBuildings()
	{
		var production = BuildingRegistry.Production;
		for (int i = 0; i < production.Count; i++)
		{
			var building = production[i];
			if (building == null)
			{
				continue;
			}
			try
			{
				var device = building as Device;
				if (device != null)
				{
					CollectDevice(device);
				}
				if (building is ConveyorConnector or ConveyorFilter)
				{
					CollectFilterBuilding(building);
				}
				if (building is Mine or Lab)
				{
					CollectMineLab(building);
				}
				var storageBuilding = building as StorageNetworkBuilding;
				if (storageBuilding != null && storageBuilding.Storage != null)
				{
					CollectStorage(KeyOf(building), storageBuilding.Storage.Item, storageBuilding.Storage.Count, building,
						null, storageBuilding.Storage);
				}
			}
			catch (Exception ex)
			{
				// try охватывает все четыре коллектора (Device/фильтр/шахта-лаборатория/склад),
				// поэтому идентифицируем здание, а не шаг — id тот же, что в ключе кэша KeyOf.
				MpLog.Dbg($"ProductionSync.CollectBuildings failed (building {building.Id}): {ex.Message}");
			}
		}
	}

	// Склады и износ единиц состава — по машинам всех компаний (в общем режиме — текущей).
	// try — НА машину (как per-building try в CollectBuildings): при устойчивом исключении
	// одна машина не должна прерывать сбор остальных — ForgetUntouchedStorages потом
	// выбрасывает кэши «не встреченных» машин, и они навсегда выпадали бы из синхронизации.
	private void CollectVehicleUnits()
	{
		var companies = new List<Company>();
		try
		{
			if (CompanyRegistry.IsSeparate)
			{
				for (int i = 0; i < CompanyRegistry.Companies.Count; i++)
				{
					var company = CompanyRegistry.GameCompany(CompanyRegistry.Companies[i]);
					if (company != null)
					{
						companies.Add(company);
					}
				}
			}
			if (companies.Count == 0 && Company.Current != null)
			{
				companies.Add(Company.Current);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ProductionSync.CollectChanges failed near CompanyRegistry.GameCompany: {ex.Message}");
		}
		for (int i = 0; i < companies.Count; i++)
		{
			var currentCompany = companies[i];
			try
			{
				var companyUnits = LazyManager<TrackUnitManager>.Current.GetAll(currentCompany);
				for (int j = 0; j < companyUnits.Count; j++)
				{
					var vehicle = companyUnits[j] as Vehicle;
					if (vehicle == null)
					{
						continue;
					}
					try
					{
						var units = vehicle.Consist.Units;
						for (int k = 0; k < units.Count; k++)
						{
							var storage = units[k].Storage;
							if (storage != null)
							{
								CollectStorage($"V:{vehicle.Id}:{k}", storage.Item, storage.Count, null, new StorageEntryDto
								{
									VehicleId = vehicle.Id,
									UnitIndex = k,
									WearTime = WearOf(units[k])
								}, storage);
							}
							else
							{
								CollectWearOnly($"V:{vehicle.Id}:{k}", vehicle.Id, k, units[k]);
							}
						}
					}
					catch (Exception ex)
					{
						MpLog.Dbg($"ProductionSync.CollectVehicleUnits failed (vehicle {vehicle.Id}): {ex.Message}");
					}
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"ProductionSync.CollectVehicleUnits failed near GetAll: {ex.Message}");
			}
		}
	}

	// Склады, которых в этом проходе не встретили (здание снесено, машина продана), забываются.
	private void ForgetUntouchedStorages()
	{
		List<string> staleStorageKeys = null;
		foreach (var lastStorage in _lastStorages)
		{
			if (!_touchedKeys.Contains(lastStorage.Key))
			{
				staleStorageKeys ??= new List<string>();
				staleStorageKeys.Add(lastStorage.Key);
			}
		}
		if (staleStorageKeys == null)
		{
			return;
		}
		foreach (string staleKey in staleStorageKeys)
		{
			_lastStorages.Remove(staleKey);
		}
	}

	private static float WearOf(VehicleUnit unit)
	{
		try
		{
			return unit.WearTime;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ProductionSync.WearOf", swallowed);
			return 0f;
		}
	}

	private void CollectWearOnly(string key, int vehicleId, int unitIndex, VehicleUnit unit)
	{
		_touchedKeys.Add(key);
		float wear = WearOf(unit);
		if (_fullCapture
			|| !_lastStorages.TryGetValue(key, out var lastCounts)
			|| lastCounts == null
			|| lastCounts.Length != 4
			|| lastCounts[0] != 0
			|| lastCounts[1] != 0
			|| lastCounts[2] != (int)(wear * 10f))
		{
			_storageBatch.Add(new StorageEntryDto
			{
				VehicleId = vehicleId,
				UnitIndex = unitIndex,
				ItemId = 0,
				Count = 0,
				WearTime = wear
			});
			if (_cacheUpdate)
			{
				_lastStorages[key] = new int[]
				{
					0,
					0,
					(int)(wear * 10f),
					0
				};
			}
		}
	}

	private void CollectStorage(string key, Item item, int count, Building building, StorageEntryDto partial, Storage rawStorage = null)
	{
		_touchedKeys.Add(key);
		int itemId = item?.AssetId ?? 0;
		int sharedAssetId = 0;
		try
		{
			if ((rawStorage?.SharedData) != null)
			{
				sharedAssetId = rawStorage.SharedData.AssetId;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ProductionSync.CollectStorage failed: {ex.Message}");
		}
		int wearTenths = (int)((partial?.WearTime ?? 0f) * 10f);
		if (_fullCapture
			|| !_lastStorages.TryGetValue(key, out var lastCounts)
			|| lastCounts == null
			|| lastCounts.Length != 5
			|| lastCounts[0] != itemId
			|| lastCounts[1] != count
			|| lastCounts[2] != wearTenths
			|| lastCounts[3] != sharedAssetId
			|| lastCounts[4] != RoutedHashOf(rawStorage))
		{
			var storage = partial ?? new StorageEntryDto();
			if (building != null)
			{
				storage.Building = BuildCapture.RefOf(building);
			}
			storage.ItemId = itemId;
			storage.Count = count;
			storage.StorageTargetId = sharedAssetId;
			int routedCargoHash = CaptureRoutedCargoes(storage, rawStorage);
			_storageBatch.Add(storage);
			if (_cacheUpdate)
			{
				_lastStorages[key] = new int[] { itemId, count, wearTenths, sharedAssetId, routedCargoHash };
			}
			MpLog.Dbg(
				$"STORAGE {key} item={itemId} count={count} "
					+ $"target={sharedAssetId}{(storage.Cargoes != null ? $" routedGroups={storage.Cargoes.Length}" : "")}"
					// F041: счётчик «всего» в лог, когда запись обрезана предохранителем —
					// тихий обрез больше не спрятать за обычной строкой снимка
					+ (storage.RoutedGroupTotal > (storage.Cargoes?.Length ?? 0)
						? $" routedTotal={storage.RoutedGroupTotal} (PARTIAL)"
						: ""));
		}
	}

	private static string KeyOf(Building building)
	{
		return $"B:{building.Id}";
	}

	public void ForceFullSnapshotForPeer(int peerKey)
	{
		// адресный полный снимок — только вошедшему.
		// Реализация через существующие батчи: сброс кэшей -> CollectChanges -> отправка
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience())
			{
				return;
			}
			// общий кэш НЕ сбрасываем: полный срез адресному пиру
			// идёт мимо кэша (updateCache=false) — регулярные дельты остальных не теряются
			CollectChanges(fullCapture: true, updateCache: false);
			// срез режется на кадры: адресный полный снимок на
			// большом мире тоже упирался в SNS-лимит 512КБ
			for (int s = 0; s < _storageBatch.Count; s += BatchChunkSize)
			{
				int count = Math.Min(BatchChunkSize, _storageBatch.Count - s);
				NetSession.SendToPeerKeyLow(peerKey, MpJson.Serialize(new NetMessage
				{
					Type = MsgType.StorageSnapshot,
					StorageSnapshot = _storageBatch.GetRange(s, count).ToArray(),
					WorldInstanceId = MultiplayerState.WorldInstanceId,
					CaptureSeq = StaleGuard.NextOutgoing()
				}));
			}
			for (int d = 0; d < _deviceBatch.Count; d += BatchChunkSize)
			{
				int chunkSize = Math.Min(BatchChunkSize, _deviceBatch.Count - d);
				NetSession.SendToPeerKeyLow(peerKey, MpJson.Serialize(new NetMessage
				{
					Type = MsgType.DeviceStatesSync,
					DeviceStates = _deviceBatch.GetRange(d, chunkSize).ToArray(),
					WorldInstanceId = MultiplayerState.WorldInstanceId,
					CaptureSeq = StaleGuard.NextOutgoing()
				}));
			}
			MpLog.Info($"PROD-RESYNC: адресный полный снимок -> peer {peerKey}");
		}
		catch (Exception ex)
		{
			MpLog.Error($"ForceFullSnapshotForPeer: {ex.Message}");
		}
	}

	public void ForceFullSnapshot()
	{
		try
		{
			_lastStorages.Clear();
			_lastDevices.Clear();
			_lastDeviceStates.Clear();
			_lastSend = 0f;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ProductionSync.ForceFullSnapshot failed: {ex.Message}");
		}
	}

	public void SendVehicleSnapshot(int vehicleId, int targetPeerKey)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience())
			{
				return;
			}
			var trackUnit = LazyManager<TrackUnitManager>.Current.FindById(vehicleId);
			var vehicle = trackUnit as Vehicle;
			if (vehicle == null)
			{
				return;
			}
			var entries = new List<StorageEntryDto>();
			var units = vehicle.Units;
			for (int i = 0; i < units.Count; i++)
			{
				var storage = units[i] != null ? units[i].Storage : null;
				if (storage != null)
				{
					var storageEntry = new StorageEntryDto
					{
						VehicleId = vehicleId,
						UnitIndex = i,
						ItemId = storage.Item?.AssetId ?? 0,
						Count = storage.Count,
						WearTime = WearOf(units[i])
					};
					try
					{
						storageEntry.StorageTargetId = storage.SharedData?.AssetId ?? 0;
					}
					catch (Exception ex)
					{
						MpLog.Dbg($"ProductionSync.SendVehicleSnapshot failed: {ex.Message}");
					}
					// routed-грузы обязаны ехать и в точечном ресинке машины: запись без Cargoes
					// заставляла клиентский fallback ApplyItemStorageContents сносить восстановленные
					// маршруты (RemoveRoutedCargoes+SetCount) до следующего полного среза
					CaptureRoutedCargoes(storageEntry, storage);
					entries.Add(storageEntry);
				}
			}
			if (entries.Count != 0)
			{
				// АДРЕСНО запрашивавшему пиру: раньше
				// targetPeerKey игнорировался и точечный ресинк улетал BroadcastLow
				// всем — лишний трафик на каждый deferred-giveup каждого клиента
				NetSession.SendToPeerKeyLow(targetPeerKey, MpJson.Serialize(new NetMessage
				{
					Type = MsgType.StorageSnapshot,
					StorageSnapshot = entries.ToArray(),
					WorldInstanceId = MultiplayerState.WorldInstanceId,
					CaptureSeq = StaleGuard.NextOutgoing()
				}));
				MpLog.Info($"PROD-RESYNC: точечный снапшот машины {vehicleId} ({entries.Count} юнитов) -> peer {targetPeerKey}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendVehicleSnapshot: {ex.Message}");
		}
	}

	public void Forget(Building building)
	{
		if (building == null)
		{
			return;
		}
		try
		{
			_lastStorages.Remove($"B:{building.Id}");
			_lastDevices.Remove($"B:{building.Id}");
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ProductionSync.Forget failed: {ex.Message}");
		}
	}

	public void BroadcastBuildingNow(Building building)
	{
		try
		{
			var deviceState = (building is Device) ? CaptureDevice((Device)building) : null;
			if (deviceState == null && (building is ConveyorConnector || building is ConveyorFilter))
			{
				deviceState = new DeviceStateDto
				{
					Building = BuildCapture.RefOf(building)
				};
			}
			// Тумблер шахты/лаборатории — адресная запись (та же форма, что CollectMineLab):
			// раньше не-Device падал в ForceFullSnapshot, который чистил ВСЕ кэши
			// дельт, и следующий такт реброадкастил полное состояние производства
			// всего мира на каждое переключение; Lab структурно идентична Mine
			// (State/IsEnabled/_elapsedTime — клиент применяет оба в ApplyMineLabState)
			if (deviceState == null && building is Mine or Lab)
			{
				int stateCode;
				bool isEnabled;
				float elapsedTime;
				if (building is Mine mine)
				{
					stateCode = (int)mine.State;
					isEnabled = mine.IsEnabled;
					elapsedTime = (float)(typeof(Mine).GetField("_elapsedTime", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(mine) ?? 0f);
				}
				else
				{
					var lab = (Lab)building;
					stateCode = (int)lab.State;
					isEnabled = lab.IsEnabled;
					elapsedTime = (float)(typeof(Lab).GetField("_elapsedTime", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(lab) ?? 0f);
				}
				var mineLabState = new DeviceStateDto
				{
					Building = BuildCapture.RefOf(building),
					State = stateCode,
					IsEnabled = isEnabled,
					ElapsedTime = elapsedTime
				};
				if (mineLabState.Building != null)
				{
					// кэш ровно тех трёх полей, что сравнивает CollectMineLab, —
					// иначе следующий такт переотправил бы запись
					_lastDevices[KeyOf(building)] = new DeviceStateDto
					{
						State = mineLabState.State,
						ElapsedTime = mineLabState.ElapsedTime,
						IsEnabled = mineLabState.IsEnabled
					};
					ModEntry.Net.Broadcast(MpJson.Serialize(new NetMessage
					{
						Type = MsgType.DeviceStatesSync,
						DeviceStates = new DeviceStateDto[] { mineLabState },
						WorldInstanceId = MultiplayerState.WorldInstanceId,
						CaptureSeq = StaleGuard.NextOutgoing()
					}));
					return;
				}
			}
			if (deviceState != null)
			{
				// см. BroadcastDeviceNow: реф + кэш дельты
				deviceState.Building = BuildCapture.RefOf(building);
				CapturePortAssignments(building, deviceState);
				if (building is Device)
				{
					// кэш ПОСЛЕ портов/фильтра — иначе следующий такт переотправлял запись
					_lastDevices[KeyOf(building)] = CloneDto(deviceState);
				}
				else if (building is ConveyorConnector || building is ConveyorFilter)
				{
					// фильтры конвейера — не Device: пишем тот же кэш, что и
					// CollectFilterBuilding (только FilterItemId тем значением, что
					// ушло в бродкаст), иначе такт сравнивал со старым фильтром
					// и переотправлял ту же смену второй раз
					_lastDevices[KeyOf(building)] = new DeviceStateDto
					{
						FilterItemId = deviceState.FilterItemId
					};
				}
				ModEntry.Net.Broadcast(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.DeviceStatesSync,
					DeviceStates = new DeviceStateDto[] { deviceState },
					WorldInstanceId = MultiplayerState.WorldInstanceId,
					CaptureSeq = StaleGuard.NextOutgoing()
				}));
			}
			else
			{
				ForceFullSnapshot();
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"BroadcastBuildingNow failed: {ex.Message}");
		}
	}

	public void BroadcastDeviceNow(Device device)
	{
		try
		{
			var deviceState = CaptureDevice(device);
			if (deviceState != null)
			{
				// CaptureDevice не ставит Building — клиентский Apply
				// делал FindByRef(null) и МОЛЧА: мгновенное подтверждение изменения
				// устройства не применялось никому (шла только дельта 2.5с). Реф +
				// обновление кэша дельты, чтобы такт не пересылал.
				deviceState.Building = BuildCapture.RefOf(device);
				CapturePortAssignments(device, deviceState);
				// кэш ПОСЛЕ портов/фильтра — иначе следующий такт переотправлял запись
				_lastDevices[KeyOf(device)] = CloneDto(deviceState);
				ModEntry.Net.Broadcast(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.DeviceStatesSync,
					DeviceStates = new DeviceStateDto[] { deviceState },
					WorldInstanceId = MultiplayerState.WorldInstanceId,
					CaptureSeq = StaleGuard.NextOutgoing()
				}));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"BroadcastDeviceNow failed: {ex.Message}");
		}
	}
}
