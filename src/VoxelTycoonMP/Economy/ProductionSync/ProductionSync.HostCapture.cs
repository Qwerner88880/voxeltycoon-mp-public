using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Researches;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;
// Производство, хост: снимок состояния устройств, шахт, лабораторий и грузов с маршрутом.
public partial class ProductionSync
{
	// Свёртка маршрутизированного груза в хэш дедупликации: станции И RouteIndex.
	// Раньше сворачивался только RouteIndex — смена станции-источника/цели при том же
	// наборе индексов не детектировалась и не ресендилась (клиент хранил устаревшие
	// маршруты). Оба потребителя (RoutedHashOf — сравнение кэша, CaptureRoutedCargoes —
	// запись кэша) обязаны сворачивать одинаково, поэтому хелпер общий.
	private static int FoldRoutedCargo(int routeHash, Cargo cargo)
	{
		routeHash = routeHash * 31 + cargo.RouteIndex;
		routeHash = routeHash * 31 + cargo.Route.SourceStation.Position.X;
		routeHash = routeHash * 31 + cargo.Route.SourceStation.Position.Z;
		routeHash = routeHash * 31 + cargo.Route.TargetStation.Position.X;
		routeHash = routeHash * 31 + cargo.Route.TargetStation.Position.Z;
		return routeHash;
	}

	private static int RoutedHashOf(Storage rawStorage)
	{
		try
		{
			var itemStorage = rawStorage as ItemStorage;
			if (itemStorage == null)
			{
				return 0;
			}
			_cargoesField ??= typeof(ItemStorage).GetField("_cargoes", BindingFlags.Instance | BindingFlags.NonPublic);
			if (_cargoesField?.GetValue(itemStorage) is not IList { Count: not 0 } cargoes)
			{
				return 0;
			}
			int routeHash = 17;
			int cargoCount = 0;
			foreach (Cargo routed in cargoes)
			{
				var cargo = routed;
				var route = cargo.Route;
				if (!((route?.SourceStation) == null) && cargo.Route.TargetStation != null)
				{
					cargoCount++;
					routeHash = FoldRoutedCargo(routeHash, cargo);
				}
			}
			return cargoCount != 0 ? routeHash : 0;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ProductionSync.RoutedHashOf", swallowed);
			return 0;
		}
	}

	private static int CaptureRoutedCargoes(StorageEntryDto entry, Storage rawStorage)
	{
		try
		{
			var itemStorage = rawStorage as ItemStorage;
			if (itemStorage == null)
			{
				return 0;
			}
			_cargoesField ??= typeof(ItemStorage).GetField("_cargoes", BindingFlags.Instance | BindingFlags.NonPublic);
			if (_cargoesField?.GetValue(itemStorage) is not IList { Count: not 0 } cargoes)
			{
				return 0;
			}
			// F041: лимит групп — ёмкость склада (групп ≤ грузов ≤ Capacity, инвариант
			// игры), с предохранителем провода. До правки здесь был молчаливый обрез
			// в 48 групп: клиент получал неполный набор навсегда и не мог это узнать.
			int storageCapacity = 0;
			try
			{
				storageCapacity = rawStorage.Capacity;
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("ProductionSync.CaptureRoutedCargoes.Capacity", swallowed);
			}
			var capture = new RoutedCargoCapture(RoutedCargoCapture.EffectiveGroupCap(storageCapacity));
			int routeHash = 17;
			int cargoCount = 0;
			foreach (Cargo routedCargo in cargoes)
			{
				var cargo = routedCargo;
				var route = cargo.Route;
				if ((route?.SourceStation) == null || route.TargetStation == null)
				{
					continue;
				}
				cargoCount++;
				routeHash = FoldRoutedCargo(routeHash, cargo);
				var sourceRef = BuildCapture.RefOf(route.SourceStation);
				var targetStationRef = BuildCapture.RefOf(route.TargetStation);
				if (sourceRef == null || targetStationRef == null)
				{
					// непредставимые (нет рефов станций) не входят и в счётчик «всего»:
					// недоставляемое в принципе не должно делать захват вечно «неполным»
					continue;
				}
				long routeKey = (sourceRef.X * 73856093L) ^ (sourceRef.Z * 19349663L) ^ (targetStationRef.X * 83492791L)
					^ (targetStationRef.Z * 2971215L) ^ cargo.RouteIndex;
				capture.Add(routeKey, sourceRef, targetStationRef, cargo.RouteIndex, cargo.SpawnTime);
			}
			capture.CopyTo(entry);
			return cargoCount != 0 ? routeHash : 0;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ProductionSync.CaptureRoutedCargoes", swallowed);
			return 0;
		}
	}

	private void CollectDevice(Device device)
	{
		string key = KeyOf(device);
		var deviceState = CaptureDevice(device);
		if (deviceState != null)
		{
			CapturePortAssignments(device, deviceState);
		}
		if (deviceState != null
			&& (_fullCapture || !_lastDevices.TryGetValue(key, out var lastState) || !DeviceEquals(lastState, deviceState)))
		{
			deviceState.Building = BuildCapture.RefOf(device);
			_deviceBatch.Add(deviceState);
			if (_cacheUpdate)
			{
				_lastDevices[key] = CloneDto(deviceState);
			}
		}
	}

	private void CollectFilterBuilding(Building building)
	{
		try
		{
			string key = KeyOf(building);
			int filterItemId = FilterOf(building);
			if (_fullCapture || !_lastDevices.TryGetValue(key, out var lastState) || lastState == null || lastState.FilterItemId != filterItemId)
			{
				_deviceBatch.Add(new DeviceStateDto
				{
					Building = BuildCapture.RefOf(building),
					FilterItemId = filterItemId
				});
				if (_cacheUpdate)
				{
					_lastDevices[key] = new DeviceStateDto
					{
						FilterItemId = filterItemId
					};
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"CollectFilterBuilding failed: {ex.Message}");
		}
	}

	private static int FilterOf(Building building)
	{
		var conveyorConnector = building as ConveyorConnector;
		if (conveyorConnector != null)
		{
			if (conveyorConnector.Filter == null)
			{
				return 0;
			}
			return conveyorConnector.Filter.AssetId;
		}
		var conveyorFilter = building as ConveyorFilter;
		if (conveyorFilter != null)
		{
			if (conveyorFilter.Filter == null)
			{
				return 0;
			}
			return conveyorFilter.Filter.AssetId;
		}
		return 0;
	}

	// _elapsedTime шахты/лаборатории — резолв один раз, как DeviceElapsedTimeField:
	// CollectMineLab читает поле на каждое здание в каждом проходе (тик 2.5 с),
	// поиск reflection-поля на каждое здание — лишняя работа в тикающем пути.
	private static readonly FieldInfo MineElapsedTimeField = typeof(Mine).GetField("_elapsedTime",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo LabElapsedTimeField = typeof(Lab).GetField("_elapsedTime",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private void CollectMineLab(Building building)
	{
		try
		{
			string key = KeyOf(building);
			int stateCode = 0;
			float elapsedTime = 0f;
			// включённость шахты/лаборатории — часть состояния: без неё в DTO клиент
			// навсегда расходится с хостом (окно и SmoothProgress читают протухший флаг)
			bool isEnabled = false;
			var mine = building as Mine;
			if (mine != null)
			{
				stateCode = (int)mine.State;
				isEnabled = mine.IsEnabled;
				try
				{
					elapsedTime = (float)(MineElapsedTimeField?.GetValue(mine) ?? 0f);
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"ProductionSync.CollectMineLab failed (#2): {ex.Message}");
				}
			}
			else
			{
				var lab = building as Lab;
				if (lab != null)
				{
					stateCode = (int)lab.State;
					// тумблер лаборатории — часть состояния, как у шахты: Lab объявляет
					// собственный IsEnabled (не Device), и без захвата здесь клиент
					// расходился с хостом навсегда — чекбокс окна лаборатории читает флаг
					isEnabled = lab.IsEnabled;
					try
					{
						elapsedTime = (float)(LabElapsedTimeField?.GetValue(lab) ?? 0f);
					}
					catch (Exception ex)
					{
						MpLog.Dbg($"ProductionSync.CollectMineLab failed: {ex.Message}");
					}
				}
			}
			var deviceState = new DeviceStateDto
			{
				State = stateCode,
				ElapsedTime = elapsedTime,
				IsEnabled = isEnabled
			};
			if (_fullCapture
				|| !_lastDevices.TryGetValue(key, out var lastState)
				|| lastState == null
				|| lastState.State != deviceState.State
				|| lastState.IsEnabled != deviceState.IsEnabled
				|| Math.Abs(lastState.ElapsedTime - deviceState.ElapsedTime) >= 2f)
			{
				deviceState.Building = BuildCapture.RefOf(building);
				_deviceBatch.Add(deviceState);
				if (_cacheUpdate)
				{
					_lastDevices[key] = new DeviceStateDto
					{
						State = deviceState.State,
						ElapsedTime = deviceState.ElapsedTime,
						IsEnabled = deviceState.IsEnabled
					};
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"CollectMineLab failed: {ex.Message}");
		}
	}

	private DeviceStateDto CaptureDevice(Device device)
	{
		try
		{
			var deviceState = new DeviceStateDto
			{
				RecipeId = device.Recipe != null ? AssetIdOf(device.Recipe) : 0,
				State = (int)device.State,
				IsEnabled = device.IsEnabled
			};
			if (DeviceElapsedTimeField != null && DeviceElapsedTimeField.GetValue(device) is float elapsedTime)
			{
				deviceState.ElapsedTime = elapsedTime;
			}
			deviceState.InputCounts = CaptureBuffers(DeviceInputBuffersField, device);
			deviceState.OutputCounts = CaptureBuffers(DeviceOutputBuffersField, device);
			return deviceState;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ProductionSync.CaptureDevice", swallowed);
			return null;
		}
	}

	private static int[] CaptureBuffers(FieldInfo field, Device device)
	{
		if (field == null || field.GetValue(device) is not IEnumerable buffers)
		{
			return null;
		}
		var bufferValues = new List<int>();
		foreach (object buffer in buffers)
		{
			if (buffer != null)
			{
				// кэш на тип элемента: отражение резолвится раз, а не каждый тик
				var elemType = buffer.GetType();
				if (!BufferElemProps.TryGetValue(elemType, out var property))
				{
					property = elemType.GetProperty("Count");
					BufferElemProps[elemType] = property;
				}
				if (property != null)
				{
					bufferValues.Add((int)property.GetValue(buffer, null));
				}
			}
		}
		if (bufferValues.Count == 0)
		{
			return null;
		}
		return bufferValues.ToArray();
	}

	private static void CapturePortAssignments(Building building, DeviceStateDto dto)
	{
		try
		{
			var device = building as Device;
			if (device != null)
			{
				dto.InputAssignments = GetConnectionIndexList(device, DeviceInputConnectionIndexesField);
				dto.OutputAssignments = GetConnectionIndexList(device, DeviceOutputConnectionIndexesField);
			}
			var conveyorConnector = building as ConveyorConnector;
			if (conveyorConnector != null)
			{
				dto.FilterItemId = conveyorConnector.Filter?.AssetId ?? 0;
			}
			var conveyorFilter = building as ConveyorFilter;
			if (conveyorFilter != null)
			{
				dto.FilterItemId = conveyorFilter.Filter?.AssetId ?? 0;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ProductionSync.CapturePortAssignments failed: {ex.Message}");
		}
	}

	// Индексы портов — резолв один раз, как DeviceInputBuffersField/DeviceOutputBuffersField:
	// GetConnectionIndexList вызывается дважды на каждое устройство в каждом проходе CollectDevice.
	private static readonly FieldInfo DeviceInputConnectionIndexesField = typeof(Device).GetField("_inputConnectionIndexes",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo DeviceOutputConnectionIndexesField = typeof(Device).GetField("_outputConnectionIndexes",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static int[] GetConnectionIndexList(Device device, FieldInfo field)
	{
		try
		{
			if (field == null || field.GetValue(device) is not List<int> indexes)
			{
				return null;
			}
			return indexes.ToArray();
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ProductionSync.GetConnectionIndexList", swallowed);
			return null;
		}
	}
}
