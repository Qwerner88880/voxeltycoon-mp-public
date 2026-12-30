using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Cities;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Показатели городов (население и подобное): хост рассылает изменения, клиент записывает.
public class CitySync
{
	private const float BroadcastIntervalSeconds = 5f;

	private float _lastBroadcastTime;

	private int _lastCityCount = -1;

	private readonly Dictionary<int, (int pop, float demand, float passenger)> _lastValues = new();

	private static readonly Dictionary<string, PropertyInfo> PropertyCache = new();

	private static PropertyInfo CachedProperty(string name)
	{
		lock (PropertyCache)
		{
			if (!PropertyCache.TryGetValue(name, out var property))
			{
				property = typeof(City).GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				PropertyCache[name] = property;
			}
			return property;
		}
	}

	/// <summary>Хост: забыть, что уже рассылалось (новый мир/сессия — разослать всё заново, с координатами).</summary>
	public void Reset()
	{
		_lastValues.Clear();
		_lastCityCount = -1;
		_lastBroadcastTime = 0f;
	}

	public void Update(NetSession net)
	{
		if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience())
		{
			return;
		}
		var cityManager = Manager<CityManager>.Current;
		if (cityManager == null)
		{
			return;
		}
		var cities = cityManager.Cities;
		// новый город (открыли регион) — рассылаем сразу, не ждём 5 с: до прихода его координат клиент
		// привязывал постройки в нём к своему городу с тем же номером
		bool cityCountChanged = cities.Count != _lastCityCount;
		if (!cityCountChanged && Time.unscaledTime - _lastBroadcastTime < BroadcastIntervalSeconds)
		{
			return;
		}
		_lastBroadcastTime = Time.unscaledTime;
		List<int> cityIds = null;
		List<int> populations = null;
		List<float> demandSatisfactions = null;
		List<float> passengerSatisfactions = null;
		List<int> cityXs = null;
		List<int> cityZs = null;
		if (cities.Count != _lastCityCount)
		{
			// число городов изменилось (открыли регион): отправляем всех заново, чтобы клиент получил координаты новых
			_lastCityCount = cities.Count;
			_lastValues.Clear();
		}
		for (int i = 0; i < cities.Count; i++)
		{
			var city = cities[i];
			if (city != null)
			{
				int population = city.Population;
				float demandSatisfaction = city.DemandSatisfaction;
				float passengerSatisfaction = city.PassengerSatisfaction;
				if (!_lastValues.TryGetValue(city.Id, out (int, float, float) lastValues)
					|| lastValues.Item1 != population
					|| Math.Abs(lastValues.Item2 - demandSatisfaction) >= 0.001f
					|| Math.Abs(lastValues.Item3 - passengerSatisfaction) >= 0.001f)
				{
					_lastValues[city.Id] = (population, demandSatisfaction, passengerSatisfaction);
					cityIds ??= new List<int>();
					populations ??= new List<int>();
					demandSatisfactions ??= new List<float>();
					passengerSatisfactions ??= new List<float>();
					cityXs ??= new List<int>();
					cityZs ??= new List<int>();
					cityXs.Add(city.Position.X);
					cityZs.Add(city.Position.Z);
					cityIds.Add(city.Id);
					populations.Add(population);
					demandSatisfactions.Add(demandSatisfaction);
					passengerSatisfactions.Add(passengerSatisfaction);
				}
			}
		}
		if (cityIds != null && cityIds.Count > 0)
		{
			string json = MpJson.Serialize(new NetMessage
			{
				Type = MsgType.CitySync,
				CityIds = cityIds.ToArray(),
				CityPopulations = populations.ToArray(),
				CityDemandSatisfactions = demandSatisfactions.ToArray(),
				CityPassengerSatisfactions = passengerSatisfactions.ToArray(),
				CityXs = cityXs.ToArray(),
				CityZs = cityZs.ToArray(),
				WorldInstanceId = MultiplayerState.WorldInstanceId,
				CaptureSeq = StaleGuard.NextOutgoing()
			});
			TraceSendBatch(cityIds, populations);
			net.Broadcast(json);
		}
	}

	public static void ApplyBatch(NetMessage msg)
	{
		if (msg.CityIds == null || msg.CityIds.Length == 0)
		{
			return;
		}
		for (int i = 0; i < msg.CityIds.Length; i++)
		{
			if (msg.CityXs != null && msg.CityZs != null && i < msg.CityXs.Length && i < msg.CityZs.Length)
			{
				CityIdMap.Learn(msg.CityIds[i], msg.CityXs[i], msg.CityZs[i]);
			}
				var city = CityIdMap.Find(msg.CityIds[i]);
				if (city != null)
				{
					try
					{
						// те же гарды, что у CityXs/CityZs: при рассинхронной длине батч
						// тихо глотался per-city catch целиком
						if (msg.CityPopulations != null && i < msg.CityPopulations.Length)
						{
							SetInt(city, "Population", msg.CityPopulations[i]);
							TraceApplyPopulation(msg, i);
						}
						if (msg.CityDemandSatisfactions != null && i < msg.CityDemandSatisfactions.Length)
						{
							SetFloat(city, "DemandSatisfaction", msg.CityDemandSatisfactions[i]);
						}
						if (msg.CityPassengerSatisfactions != null && i < msg.CityPassengerSatisfactions.Length)
						{
							SetFloat(city, "PassengerSatisfaction", msg.CityPassengerSatisfactions[i]);
						}
					}
					catch (Exception ex)
					{
						// клиент: один город батча; периодический снимок городов переприменит
						MpLog.WorldFault("CitySync.ApplyBatch", ex);
					}
				}
				else if (LiveTest.Active)
				{
					// батч пришёл, но города нет в карте: значение хоста не применено, у гостя остаётся своё
					MpLog.Info($"CITYSYNC-APPLY-MISS: city={msg.CityIds[i]} — города нет в карте, значение батча не применено");
				}
			}
		// Learn выше мог выучить новые номера городов — насос отложенных привязок дёргаем на месте,
		// не дожидаясь следующего сообщения роста (иначе хвост всплеска роста сбрасывался по дедлайну 60с)
		CityGrowthSync.RetryPendingCityBindings();
	}

	/// <summary>Клиент: показатели, которые игра выводит из присланных хостом, считают её же методы.
	/// Статус только растёт; уведомление о нём игра шлёт сама. Наличие методов сверяет ReflectionSmoke.</summary>
	internal static void RefreshClientFigures(City city, ref float satisfaction)
	{
		satisfaction = (float)CallGame(city, "GetSatisfaction");
		CallGame(city, "InvalidateGrowIntervalDays");
		CallGame(city, "InvalidateStatus");
	}

	private static object CallGame(City city, string name)
	{
		var method = typeof(City).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
		return method != null ? method.Invoke(city, null) : throw new MissingMethodException(nameof(City), name);
	}

	private static void SetInt(City city, string name, int value)
	{
		var property = CachedProperty(name);
		if (property != null && property.CanWrite)
		{
			property.SetValue(city, value, null);
		}
	}

	private static void SetFloat(City city, string name, float value)
	{
		var property = CachedProperty(name);
		if (property != null && property.CanWrite)
		{
			property.SetValue(city, value, null);
		}
	}

	// LiveTest-диагностика: население, которое хост отправляет в CitySync-батче.
	// Раньше значения батчей в лог не попадали — источник населения, прочитанного гостем,
	// по логам прогона не устанавливался (LIVETEST_PLAN, пункт 12)
	private static void TraceSendBatch(List<int> cityIds, List<int> populations)
	{
		if (!LiveTest.Active)
		{
			return;
		}
		for (int i = 0; i < cityIds.Count; i++)
		{
			MpLog.Info($"CITYSYNC-SEND: city={cityIds[i]} pop={populations[i]}");
		}
	}

	// LiveTest-диагностика: население, которое гость применяет из CitySync-батча (LIVETEST_PLAN, пункт 12)
	private static void TraceApplyPopulation(NetMessage msg, int index)
	{
		if (LiveTest.Active && msg.CityPopulations != null && index < msg.CityPopulations.Length)
		{
			MpLog.Info($"CITYSYNC-APPLY: city={msg.CityIds[index]} pop={msg.CityPopulations[index]}");
		}
	}
}
