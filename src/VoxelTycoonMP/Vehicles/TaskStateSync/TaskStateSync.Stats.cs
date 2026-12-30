using System;
using System.Collections.Generic;
using System.Reflection;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;
// Счётчики машин и станций: сбор на хосте и запись у клиента.
public static partial class TaskStateSync
{
	private static void SendStats(NetSession net)
	{
		try
		{
			List<VehicleStatsDto> vehicleStats = null;
			List<StationStatsDto> stationStats = null;
			HashSet<string> liveStatsKeys = null;
			// separate: статистика машин ВСЕХ компаний реестра (раньше — только
			// Company.Current хоста, и окна чужих компаний показывали пустоту;
			// иначе окна чужих компаний показывали пустоту)
			List<Company> companies = null;
			if (CompanyRegistry.IsSeparate)
			{
				foreach (var record in CompanyRegistry.Companies)
				{
					var resolved = CompanyRegistry.GameCompany(record);
					if (resolved != null)
					{
						companies ??= new List<Company>();
						companies.Add(resolved);
					}
				}
			}
			else if (Company.Current != null)
			{
				companies = new List<Company> { Company.Current };
			}
			if (companies != null)
			{
				foreach (var company in companies)
				{
					var units = LazyManager<TrackUnitManager>.Current.GetAll(company);
					for (int i = 0; i < units.Count; i++)
					{
						var trackUnit = units[i];
						var vehicle = trackUnit as Vehicle;
						if (vehicle != null)
						{
							string key = $"V{vehicle.Id}";
							(liveStatsKeys ??= new HashSet<string>()).Add(key);
							// ключ дельты — только публичные Sum/Lifetime (как у transferred/money):
							// массивы счётчиков через CounterSyncHelper читаем ниже, лишь когда ключ
							// изменился — иначе Read*Counter аллоцировал бы их зря на каждую машину каждые 8 с
							var transferKey = StatsKeyOf(vehicle.ItemsTransferredCounter.Sum(0), vehicle.ItemsTransferredCounter.Lifetime,
								vehicle.MoneyEarnedCounter.Sum(0), vehicle.MoneyEarnedCounter.Lifetime, 0, 0);
							string vehicleStatsKey =
								$"{transferKey}/{vehicle.RunningCostsCounter.Lifetime:0.##}/{(double)vehicle.WorldTraveledDistanceCounter.Lifetime:0.##}";
							if (!Session.Current.LastStatsKey.TryGetValue(key, out var lastKey) || !(lastKey == vehicleStatsKey))
							{
								Session.Current.LastStatsKey[key] = vehicleStatsKey;
								vehicleStats ??= new List<VehicleStatsDto>();
								vehicleStats.Add(new VehicleStatsDto
								{
									VehicleId = vehicle.Id,
									Transferred = CaptureIntCounter(vehicle.ItemsTransferredCounter),
									Money = CaptureDoubleCounter(vehicle.MoneyEarnedCounter),
									RunningCosts = CaptureDoubleCounter(vehicle.RunningCostsCounter),
									Distance = FloatToDto(CounterSyncHelper.ReadFloatCounter(vehicle.WorldTraveledDistanceCounter))
								});
							}
						}
					}
				}
				var buildings = LazyManager<BuildingManager>.Current.GetAll();
				for (int i = 0; i < buildings.Count; i++)
				{
					var building = buildings[i];
					var station = building as VehicleStation;
					if (station != null)
					{
						string stationKey = $"S{station.Id}";
						(liveStatsKeys ??= new HashSet<string>()).Add(stationKey);
						string stationStatsKey = StatsKeyOf(station.ItemsProcessedCounter.Sum(0),
							station.ItemsProcessedCounter.Lifetime, station.MoneyEarnedCounter.Sum(0),
							station.MoneyEarnedCounter.Lifetime, station.VehiclesServicedCounter.Sum(0),
							station.VehiclesServicedCounter.Lifetime);
						if (!Session.Current.LastStatsKey.TryGetValue(stationKey, out var previousStationKey) || !(previousStationKey == stationStatsKey))
						{
							Session.Current.LastStatsKey[stationKey] = stationStatsKey;
							stationStats ??= new List<StationStatsDto>();
							stationStats.Add(new StationStatsDto
							{
								Building = BuildCapture.RefOf(station),
								Processed = CaptureIntCounter(station.ItemsProcessedCounter),
								Money = CaptureDoubleCounter(station.MoneyEarnedCounter),
								Serviced = CaptureIntCounter(station.VehiclesServicedCounter)
							});
						}
					}
				}
				// хостовая чистка: OnVehicleRemoved вызывается только на клиенте —
				// записи удалённых машин/станций иначе жили бы здесь до ResetCache
				if (liveStatsKeys != null && Session.Current.LastStatsKey.Count > 0)
				{
					List<string> staleStatsKeys = null;
					foreach (var statsKey in Session.Current.LastStatsKey.Keys)
					{
						if (!liveStatsKeys.Contains(statsKey))
						{
							(staleStatsKeys ??= new List<string>()).Add(statsKey);
						}
					}
					if (staleStatsKeys != null)
					{
						for (int i = 0; i < staleStatsKeys.Count; i++)
						{
							Session.Current.LastStatsKey.Remove(staleStatsKeys[i]);
						}
					}
				}
			}
			if (vehicleStats != null || stationStats != null)
			{
				net.BroadcastLow(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.VehicleStatsSync,
					VehicleStats = vehicleStats?.ToArray(),
					StationStats = stationStats?.ToArray(),
					WorldInstanceId = MultiplayerState.WorldInstanceId,
					CaptureSeq = StaleGuard.NextOutgoing()
				}));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"TaskStateSync.SendStats failed: {ex.Message}");
		}
	}

	private static string StatsKeyOf(long a1, long a2, double b1, double b2, long c1 = 0, long c2 = 0)
	{
		return $"{a1}/{a2}/{b1:0.##}/{b2:0.##}/{c1}/{c2}";
	}

	private static DoubleCounterDto FloatToDto((double[] data, double lifetime, int day, int index) read)
	{
		var counter = new DoubleCounterDto();
		(counter.Data, counter.Lifetime, counter.CurrentDay, counter.CurrentIndex) = read;
		return counter;
	}

	private static IntCounterDto CaptureIntCounter(TimeSpanCounterInt counter)
	{
		int days = counter.Days;
		var counterDto = new IntCounterDto
		{
			Data = new long[days]
		};
		for (int i = 0; i < days; i++)
		{
			counterDto.Data[i] = counter.Get(i);
		}
		counterDto.Lifetime = counter.Lifetime;
		ReadCounterInternals(counter, counterDto, null);
		return counterDto;
	}

	private static DoubleCounterDto CaptureDoubleCounter(TimeSpanCounterDouble counter)
	{
		int days = counter.Days;
		var counterDto = new DoubleCounterDto
		{
			Data = new double[days]
		};
		for (int i = 0; i < days; i++)
		{
			counterDto.Data[i] = counter.Get(i);
		}
		counterDto.Lifetime = counter.Lifetime;
		ReadCounterInternals(counter, null, counterDto);
		return counterDto;
	}

	private static void ReadCounterInternals(object counter, IntCounterDto intDto, DoubleCounterDto doubleDto)
	{
		try
		{
			// Поля объявлены в базовом TimeSpanCounter<T>: поиск по типу наследника
			// (TimeSpanCounterInt/Double) всегда давал null, и день и индекс снимка
			// оставались нулями — статистика к гостю не применялась
			Type declared = counter.GetType().BaseType ?? counter.GetType();
			object currentDayValue = declared.GetField("_currentDay", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(counter);
			object currentIndexValue = declared.GetField("_currentIndex", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(counter);
			if (intDto != null)
			{
				intDto.CurrentDay = (int)currentDayValue;
				intDto.CurrentIndex = (int)currentIndexValue;
			}
			if (doubleDto != null)
			{
				doubleDto.CurrentDay = (int)currentDayValue;
				doubleDto.CurrentIndex = (int)currentIndexValue;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"TaskStateSync.ReadCounterInternals failed: {ex.Message}");
		}
	}

	public static void ApplyStats(NetMessage msg)
	{
		if (msg == null)
		{
			return;
		}
		if (msg.VehicleStats != null)
		{
			for (int i = 0; i < msg.VehicleStats.Length; i++)
			{
				try
				{
					var vehicle = VehicleSync.FindByIdSafe(msg.VehicleStats[i].VehicleId);
					if (vehicle != null)
					{
						ApplyIntCounter(vehicle.ItemsTransferredCounter, msg.VehicleStats[i].Transferred);
						ApplyDoubleCounter(vehicle.MoneyEarnedCounter, msg.VehicleStats[i].Money);
						if (msg.VehicleStats[i].RunningCosts?.Data != null)
						{
							ApplyDoubleCounter(vehicle.RunningCostsCounter, msg.VehicleStats[i].RunningCosts);
						}
						if (msg.VehicleStats[i].Distance?.Data != null)
						{
							CounterSyncHelper.WriteFloatCounter(vehicle.WorldTraveledDistanceCounter, msg.VehicleStats[i].Distance.Data,
								msg.VehicleStats[i].Distance.Lifetime, msg.VehicleStats[i].Distance.CurrentDay,
								msg.VehicleStats[i].Distance.CurrentIndex);
						}
					}
				}
				catch (Exception ex)
				{
					MpLog.Error($"ApplyStats(vehicle) failed: {ex.Message}");
				}
			}
		}
		if (msg.StationStats == null)
		{
			return;
		}
		ApplyStationStats(msg.StationStats);
	}

	// Статистика станций: постройки всех записей разрешаются одним батч-проходом —
	// на каждую запись шёл свой поиск по всем зданиям мира
	private static void ApplyStationStats(StationStatsDto[] stats)
	{
		var references = new BuildingRefDto[stats.Length];
		for (int i = 0; i < stats.Length; i++)
		{
			references[i] = stats[i]?.Building;
		}
		var buildings = BuildCapture.FindByRefs(references);
		for (int i = 0; i < stats.Length; i++)
		{
			try
			{
				var station = buildings[i] as VehicleStation;
				if (station != null)
				{
					ApplyIntCounter(station.ItemsProcessedCounter, stats[i].Processed);
					ApplyDoubleCounter(station.MoneyEarnedCounter, stats[i].Money);
					ApplyIntCounter(station.VehiclesServicedCounter, stats[i].Serviced);
				}
			}
			catch (Exception stationStatsError)
			{
				MpLog.Error($"ApplyStats(station) failed: {stationStatsError.Message}");
			}
		}
	}

	private static void ApplyIntCounter(TimeSpanCounterInt counter, IntCounterDto dto)
	{
		if (counter == null || dto?.Data == null)
		{
			return;
		}
		try
		{
			int dayDelta = LocalDayDelta(dto.CurrentDay);
			for (int i = 0; i < counter.Days; i++)
			{
				int offset = i + dayDelta;
				if (offset < 0 || offset >= counter.Days)
				{
					// день снимка вне локального окна: ещё не наступил (клиент отстаёт)
					// либо уже вытеснен ротацией (опережает больше, чем на окно)
					continue;
				}
				counter.Set(offset, (int)((i < dto.Data.Length) ? dto.Data[i] : 0));
			}
			WriteCounterLifetime(counter, dto.Lifetime);
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyIntCounter failed: {ex.Message}");
		}
	}

	private static void ApplyDoubleCounter(TimeSpanCounterDouble counter, DoubleCounterDto dto)
	{
		if (counter == null || dto?.Data == null)
		{
			return;
		}
		try
		{
			int dayDelta = LocalDayDelta(dto.CurrentDay);
			for (int i = 0; i < counter.Days; i++)
			{
				int offset = i + dayDelta;
				if (offset < 0 || offset >= counter.Days)
				{
					continue;
				}
				counter.Set(offset, (i < dto.Data.Length) ? dto.Data[i] : 0.0);
			}
			WriteCounterLifetime(counter, dto.Lifetime);
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyDoubleCounter failed: {ex.Message}");
		}
	}

	/// <summary>Сдвиг локальной игровой даты относительно дня снимка. Data[i] DTO — день
	/// (CurrentDay снимка − i), а Set пишет относительно ЛОКАЛЬНОГО текущего дня: Invalidate
	/// внутри Set пересчитывает позицию счётчика по часам мира. Раньше позиция перезаписывалась
	/// позицией хоста ДО записи значений, но первый же Set её возвращал — при опережении
	/// клиентской даты на k дней каждый день снимка ложился в слот на k дней новее
	/// (несоответствующий срез против хоста). Корректное место для Data[i] — offset i+delta.</summary>
	private static int LocalDayDelta(int dtoCurrentDay)
	{
		try
		{
			// та же арифметика дня, что в TimeSpanCounter.Invalidate
			int localDay = (int)(LazyManager<TimeManager>.Current.DateTime - default(DateTime)).TotalDays;
			return localDay - dtoCurrentDay;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"TaskStateSync.LocalDayDelta failed: {ex.Message}");
			return 0;
		}
	}

	private static void WriteCounterLifetime(object counter, object lifetime)
	{
		try
		{
			Type declared = counter.GetType().BaseType ?? counter.GetType();
			var field = declared.GetField("<Lifetime>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
			if (field != null)
			{
				field.SetValue(counter, Convert.ChangeType(lifetime, field.FieldType));
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"TaskStateSync.WriteCounterLifetime failed: {ex.Message}");
		}
	}
}
