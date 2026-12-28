using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Cities;
using VoxelTycoon.Deposits;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Медленное состояние мира (месторождения, стоимость компаний, фонды городов, связи складов): сбор на хосте и рассылка.
public static partial class WorldStateSync
{
	public class DepositDto
	{
		public int Id;

		public float Count;
	}

	public class CompanyValueDto
	{
		public int CompanyId;

		public double Value;
	}

	public class DemandClosingDto
	{
		public int ItemId;

		public int Warning;
	}

	public class CityFundDto
	{
		public int CityId;

		public float LastFundTime;

		public List<DemandClosingDto> Closings;
	}

	public class UnitServiceDto
	{
		public int VehicleId;

		public int UnitIndex;

		public long[] Data;

		public long Lifetime;

		public int Day;

		public int Index;
	}

	public class WorldStateDto
	{
		public List<DepositDto> Deposits = new();

		public List<int> HqLevels = new();

		public List<CompanyValueDto> Companies = new();

		public List<CityFundDto> Cities = new();

		public List<UnitServiceDto> Services = new();

		public int[] DisabledLinks;
	}

	private const float SendInterval = 12f;

	private const float DepositEpsilon = 0.5f;

	private const double CompanyValueEpsilon = 1.0;

	private static float _lastSendTime;

	private static readonly Dictionary<int, int> _lastHqLevel = new();

	private static readonly Dictionary<int, float> _lastDeposit = new();

	private static readonly Dictionary<int, double> _lastCompanyValue = new();

	private static readonly Dictionary<int, float> _lastCityFund = new();

	private static readonly Dictionary<string, int> _lastClosing = new();

	private static readonly Dictionary<string, string> _lastUnit = new();

	private static int _lastLinksHash = -1;

	private static readonly HashSet<long> _desiredDisabledLinks = new();

	private static readonly HashSet<long> _appliedDisabledLinks = new();

	private static FieldInfo _isEnabledField;

	private static FieldInfo _idToNodeField;

	private static FieldInfo _closingField;

	private static readonly HashSet<string> _missingFieldsLogged = new();

	private static FieldInfo ResolveField(Type type, string name, FieldInfo cached)
	{
		if (cached != null)
		{
			return cached;
		}
		cached = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
		if (cached == null && _missingFieldsLogged.Add($"{type.Name}.{name}"))
		{
			MpLog.Error($"WorldStateSync: поле не найдено {type.Name}.{name} — обновление игры? Синхронизация этой секции отключена.");
		}
		return cached;
	}

	public static void TickHost()
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && net.IsHost && net.HasAudience())
			{
				float now = Time.unscaledTime;
				if (now - _lastSendTime >= SendInterval)
				{
					_lastSendTime = now;
					Send();
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"WorldStateSync.TickHost failed: {ex.Message}");
		}
	}

	public static void FlushNow()
	{
		try
		{
			_lastSendTime = Time.unscaledTime;
			Send();
		}
		catch (Exception ex)
		{
			MpLog.Error($"WorldStateSync.FlushNow failed: {ex.Message}");
		}
	}

	/// <summary>Хост: новый клиент стал готов (host-ветка HandleCase_ClientReady) —
	/// сбросить дедуп-кэши и разослать всем ПОЛНЫЙ снимок: без сброса новичок не
	/// получил бы секцию до её следующего изменения. Точечной доставки у канала нет
	/// (в отличие от StatsSync.SendFullSnapshotToPeer с его обходом дедупа) — бродкаст
	/// уходит всем, повторное применение у играющих клиентов идемпотентно. Клиентские
	/// множества связей (_desired/_appliedDisabledLinks) не трогаем: на хосте они
	/// не используются (хост читает реальное состояние игры, а не сходится к желаемому).</summary>
	public static void SendFullSnapshotToAll()
	{
		try
		{
			_lastDeposit.Clear();
			_lastCompanyValue.Clear();
			_lastHqLevel.Clear();
			_lastCityFund.Clear();
			_lastClosing.Clear();
			_lastUnit.Clear();
			_lastLinksHash = -1;
			_lastSendTime = Time.unscaledTime;
			Send();
		}
		catch (Exception ex)
		{
			MpLog.Error($"WorldStateSync.SendFullSnapshotToAll failed: {ex.Message}");
		}
	}

	private static void Send()
	{
		var worldState = new WorldStateDto();
		if ((0 | (CaptureDeposits(worldState) ? 1 : 0) | (CaptureCompanyValues(worldState) ? 1 : 0)
			| (CaptureCityFunds(worldState) ? 1 : 0) | (CaptureUnits(worldState) ? 1 : 0)
			| (CaptureLinks(worldState) ? 1 : 0)) != 0)
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && net.IsHost && net.HasAudience())
			{
				net.Broadcast(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.WorldStateSync,
					StatsJson = MpJson.Serialize(worldState),
					WorldInstanceId = MultiplayerState.WorldInstanceId,
					CaptureSeq = StaleGuard.NextOutgoing()
				}));
			}
		}
	}

	private static bool CaptureDeposits(WorldStateDto dto)
	{
		try
		{
			var deposits = Manager<DepositManager>.Current.GetAll();
			bool changed = false;
			for (int i = 0; i < deposits.Count; i++)
			{
				var deposit = deposits[i];
				if (deposit != null)
				{
					float count = deposit.Count;
					if (!_lastDeposit.TryGetValue(deposit.Id, out var lastValue) || Math.Abs(count - lastValue) >= DepositEpsilon)
					{
						_lastDeposit[deposit.Id] = count;
						dto.Deposits.Add(new DepositDto
						{
							Id = deposit.Id,
							Count = count
						});
						changed = true;
					}
				}
			}
			return changed;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"WorldStateSync.CaptureDeposits: {ex.Message}");
			return false;
		}
	}

	private static bool CaptureCompanyValues(WorldStateDto dto)
	{
		try
		{
			var companies = Manager<CompanyManager>.Current.GetAll();
			bool changed = false;
			for (int i = 0; i < companies.Count; i++)
			{
				var company = companies[i];
				if (company != null)
				{
					double companyValue = company.Value;
					if (!_lastCompanyValue.TryGetValue(company.Id, out var previousCompanyValue)
						|| Math.Abs(companyValue - previousCompanyValue) >= CompanyValueEpsilon)
					{
						_lastCompanyValue[company.Id] = companyValue;
						dto.Companies.Add(new CompanyValueDto
						{
							CompanyId = company.Id,
							Value = companyValue
						});
						changed = true;
					}
					var headquarters = company.Headquarters;
					if (headquarters != null)
					{
						// уровни уходят с каждой посылкой, а не только при изменении: гость, у
						// которого уровень не применился, догонит его со следующей. Сама посылка
						// из-за неизменных уровней не создаётся
						dto.HqLevels.Add(company.Id);
						dto.HqLevels.Add(headquarters.Level);
						if (!_lastHqLevel.TryGetValue(company.Id, out var previousHqLevel) || previousHqLevel != headquarters.Level)
						{
							_lastHqLevel[company.Id] = headquarters.Level;
							changed = true;
						}
					}
				}
			}
			return changed;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"WorldStateSync.CaptureCompanyValues: {ex.Message}");
			return false;
		}
	}

	private static bool CaptureCityFunds(WorldStateDto dto)
	{
		try
		{
			var cities = Manager<CityManager>.Current.Cities;
			bool changed = false;
			var touchedClosings = new HashSet<string>();
			for (int i = 0; i < cities.Count; i++)
			{
				var city = cities[i];
				if (city == null)
				{
					continue;
				}
				CityFundDto fund = null;
				float lastFundTime = city.LastFundTime;
				if (!_lastCityFund.TryGetValue(city.Id, out var lastValue) || Math.Abs(lastFundTime - lastValue) > 0.01f)
				{
					_lastCityFund[city.Id] = lastFundTime;
					fund = new CityFundDto
					{
						CityId = city.Id,
						LastFundTime = lastFundTime
					};
				}
				var demands = city.Demands;
				if (demands != null)
				{
					for (int j = 0; j < demands.Count; j++)
					{
						var demand = demands[j];
						if ((demand?.Item) != null)
						{
							string key = $"{city.Id}:{demand.Item.AssetId}";
							touchedClosings.Add(key);
							int closingWarning = ReadClosing(demand);
							if (!_lastClosing.TryGetValue(key, out var previousClosingWarning) || previousClosingWarning != closingWarning)
							{
								_lastClosing[key] = closingWarning;
								fund ??= new CityFundDto
								{
									CityId = city.Id,
									LastFundTime = lastFundTime
								};
								(fund.Closings ??= new List<DemandClosingDto>()).Add(new DemandClosingDto
								{
									ItemId = demand.Item.AssetId,
									Warning = closingWarning
								});
							}
						}
					}
				}
				if (fund != null)
				{
					dto.Cities.Add(fund);
					changed = true;
				}
			}
			// спрос, которого в этом проходе не встретили (закрыт и удалён из города),
			// забывается — иначе запись живёт вечно, а возобновившийся спрос с тем же
			// warning подавлялся бы старым значением
			ForgetUntouched(_lastClosing, touchedClosings);
			return changed;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"WorldStateSync.CaptureCityFunds: {ex.Message}");
			return false;
		}
	}

	private static bool CaptureUnits(WorldStateDto dto)
	{
		try
		{
			var companies = Manager<CompanyManager>.Current.GetAll();
			bool changed = false;
			var touchedUnits = new HashSet<string>();
			for (int i = 0; i < companies.Count; i++)
			{
				if (companies[i] == null)
				{
					// как CaptureCompanyValues: гипотетическая null-запись прерывала
					// захват юнитов на каждом тике
					continue;
				}
				var companyTrackUnits = LazyManager<TrackUnitManager>.Current.GetAll(companies[i]);
				for (int j = 0; j < companyTrackUnits.Count; j++)
				{
					var trackUnit = companyTrackUnits[j];
					var vehicle = trackUnit as Vehicle;
					if (vehicle == null)
					{
						continue;
					}
					var units = vehicle.Units;
					for (int k = 0; k < units.Count; k++)
					{
						var unit = units[k];
						if (unit == null)
						{
							continue;
						}
						string key = $"{vehicle.Id}:{k}";
						touchedUnits.Add(key);
						// износ убран из этого канала (его пишет ProductionSync ~2.5с);
						// подпись — только счётчик сервиса
						(long[], long, int, int) serviceCounter = CounterSyncHelper.ReadIntCounter(unit.ServiceCounter);
					string unitStateKey = $"{serviceCounter.Item2}/{SumOf(serviceCounter.Item1)}";
					// первое наблюдение тоже уезжает (паттерн остальных секций «!TryGetValue || changed»):
					// раньше блок добавления был вложен в TryGetValue — юнит запоминался,
					// не отправившись, и полный ресинк SendFullSnapshotToAll не нёс ему ничего
					if (_lastUnit.TryGetValue(key, out var lastKey) && lastKey == unitStateKey)
					{
						continue;
					}
					var services = dto.Services;
					var serviceDto = new UnitServiceDto
					{
						VehicleId = vehicle.Id,
						UnitIndex = k
					};
					(serviceDto.Data, serviceDto.Lifetime, serviceDto.Day, serviceDto.Index) = serviceCounter;
					services.Add(serviceDto);
					changed = true;
					_lastUnit[key] = unitStateKey;
				}
			}
		}
			// вагоны, которых в этом проходе не встретили (проданы/снесены), забываются:
			// id машин монотонны — без этого _lastUnit растёт весь сеанс
			ForgetUntouched(_lastUnit, touchedUnits);
			return changed;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"WorldStateSync.CaptureUnits: {ex.Message}");
			return false;
		}
	}

	private static long SumOf(long[] data)
	{
		long sum = 0;
		if (data != null)
		{
			for (int i = 0; i < data.Length; i++)
			{
				sum += data[i];
			}
		}
		return sum;
	}

	// Записи дедупа, чьих объектов не было в этом проходе (как ForgetUntouchedStorages
	// в ProductionSync), забываются: кэш держит только живые объекты, иначе проданные
	// вагоны и закрытый спрос копились бы весь сеанс.
	private static void ForgetUntouched<TValue>(Dictionary<string, TValue> lastValues, HashSet<string> touchedKeys)
	{
		List<string> staleKeys = null;
		foreach (var entry in lastValues)
		{
			if (!touchedKeys.Contains(entry.Key))
			{
				staleKeys ??= new List<string>();
				staleKeys.Add(entry.Key);
			}
		}
		if (staleKeys == null)
		{
			return;
		}
		foreach (string staleKey in staleKeys)
		{
			lastValues.Remove(staleKey);
		}
	}

	private static bool CaptureLinks(WorldStateDto dto)
	{
		try
		{
			var disabledLinkPairs = ReadDisabledLinkPairs();
			if (disabledLinkPairs == null)
			{
				return false;
			}
			int linksHash = 17;
			for (int i = 0; i < disabledLinkPairs.Count; i++)
			{
				linksHash = linksHash * 31 + disabledLinkPairs[i];
			}
			if (linksHash == _lastLinksHash)
			{
				return false;
			}
			_lastLinksHash = linksHash;
			dto.DisabledLinks = disabledLinkPairs.ToArray();
			return true;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"WorldStateSync.CaptureLinks: {ex.Message}");
			return false;
		}
	}

	private static List<int> ReadDisabledLinkPairs()
	{
		var field = _isEnabledField = ResolveField(typeof(StorageNetworkManager), "_isEnabled", _isEnabledField);
		if (field == null)
		{
			return null;
		}
		// тип поля известен статически — Dictionary<(int,int),bool> (game StorageNetworkManager.cs:95):
		// перечисляем типизированно без отражения, как Write у самой игры (:370);
		// сменившийся тип = обновление игры, секция отключается тем же контрактом, что отсутствующее поле
		if (field.GetValue(LazyManager<StorageNetworkManager>.Current) is not IEnumerable<KeyValuePair<(int, int), bool>> enabledMap)
		{
			return null;
		}
		var idToNode = (_idToNodeField = ResolveField(typeof(StorageNetworkManager), "_idToNode",
			_idToNodeField))?.GetValue(LazyManager<StorageNetworkManager>.Current) as IDictionary;
		var pairs = new List<(int, int)>();
		foreach (var entry in enabledMap)
		{
			if (!entry.Value && (idToNode == null || idToNode.Contains(entry.Key.Item1) && idToNode.Contains(entry.Key.Item2)))
			{
				pairs.Add(entry.Key);
			}
		}
		pairs.Sort((x, y) =>
		{
			int comparison = x.Item1.CompareTo(y.Item1);
			return comparison == 0 ? x.Item2.CompareTo(y.Item2) : comparison;
		});
		var flattenedPairs = new List<int>(pairs.Count * 2);
		for (int pairIndex = 0; pairIndex < pairs.Count; pairIndex++)
		{
			flattenedPairs.Add(pairs[pairIndex].Item1);
			flattenedPairs.Add(pairs[pairIndex].Item2);
		}
		return flattenedPairs;
	}

	private static long LinkKey(int a, int b)
	{
		return (long)(((ulong)(uint)a << 32) | (uint)b);
	}

	private static int ReadClosing(CityDemand demand)
	{
		object warningValue = (_closingField = ResolveField(typeof(CityDemand), "_closingWarningValue", _closingField))?.GetValue(demand);
		if (warningValue is int)
		{
			return (int)warningValue;
		}
		return 0;
	}

	private static Item FindItemById(int assetId)
	{
		try
		{
			// игровой словарь _assets даёт O(1) без List-аллокации на каждый вызов:
			// на полном ресинке закрывания всех городов сканировали библиотеку по
			// разу на запись. TryGet ещё и развязывает легаси-id (RegisterBinding),
			// чего линейный поиск не делал; по отсутствующему id — false, тот же
			// контракт null, что был здесь (как StatsSync.FindItemById)
			return Manager<AssetLibrary>.Current.TryGet<Item>(assetId, out var item) ? item : null;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"WorldStateSync.FindItemById failed: {ex.Message}");
		}
		return null;
	}

	public static void Reset()
	{
		_lastHqLevel.Clear();
		_lastDeposit.Clear();
		_lastCompanyValue.Clear();
		_lastCityFund.Clear();
		_lastClosing.Clear();
		_lastUnit.Clear();
		_lastLinksHash = -1;
		_desiredDisabledLinks.Clear();
		_appliedDisabledLinks.Clear();
		_lastSendTime = 0f;
		_missingFieldsLogged.Clear();
	}
}
