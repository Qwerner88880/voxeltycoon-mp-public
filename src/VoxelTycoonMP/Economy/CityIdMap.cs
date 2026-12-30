using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Cities;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Номера городов хоста и клиента расходятся: при открытии региона каждая сторона сама порождает его города
// (Region.Generate) и берёт id из своего счётчика. В логе 15.10 события хоста ссылались на города 36–45, которых у
// клиента не было под такими номерами (6300 ошибок «key not present», население/деньги новых городов не доходили).
// Хост присылает вместе с показателями города его координаты (CitySync.CityXs/CityZs); клиент сопоставляет город
// хоста с локальным по положению и дальше все входящие номера переводит через эту карту.
internal static class CityIdMap
{
	// город живёт в одной точке: допуск на округление и сдвиг якоря между сборками
	private const int PositionTolerance = 12;

	// забывается вместе с сетевой игрой: поле в State отдельно сбрасывать не нужно
	private sealed class State
	{
		internal readonly Dictionary<int, int> HostToLocal = new();

		// обратная карта для ToHost: O(1)-перевод вместо обхода _hostToLocal по значениям и детерминированный
		// выбор вместо «первого совпавшего по порядку обхода словаря»; держится зеркально прямой при Learn/Reset
		internal readonly Dictionary<int, int> LocalToHost = new();

		// города хоста, которых по координатам здесь нет: Find возвращает null, а не чужой город с тем же номером
		internal readonly HashSet<int> Absent = new();
	}

	private static readonly SessionData<State> Session = new();

	public static void Reset()
	{
		Session.Reset();
	}

	/// <summary>Номер локального города клиента в нумерации хоста — для всего, что клиент отправляет хосту
	/// (штаб-квартира, куски путей). Без этого после открытия региона хост вязал постройку клиента к своему
	/// городу с тем же номером, то есть к другому городу. На хосте карта пуста — номер как есть.</summary>
	public static int ToHost(int localCityId)
	{
		return Session.Current.LocalToHost.TryGetValue(localCityId, out var hostCityId) ? hostCityId : localCityId;
	}

	/// <summary>Город по номеру из сообщения хоста; null — такого города здесь нет (без исключения).</summary>
	public static City Find(int hostCityId)
	{
		var manager = Manager<CityManager>.Current;
		if (manager == null)
		{
			return null;
		}
		if (Session.Current.Absent.Contains(hostCityId))
		{
			return null;
		}
		int localId = Session.Current.HostToLocal.TryGetValue(hostCityId, out var mapped) ? mapped : hostCityId;
		// Перебор, а не FindById: на неизвестном номере тот бросает исключение, и у гостя, открывшего регион,
		// их набегал миллион. Городов в мире десятки, обёртка Cities список не копирует
		var cities = manager.Cities;
		for (int i = 0; i < cities.Count; i++)
		{
			if (cities[i].Id == localId)
			{
				return cities[i];
			}
		}
		return null;
	}

	/// <summary>Запомнить соответствие по координатам города хоста.</summary>
	public static void Learn(int hostCityId, int x, int z)
	{
		var manager = Manager<CityManager>.Current;
		if (manager == null)
		{
			return;
		}
		City best = null;
		long bestDistance = long.MaxValue;
		var cities = manager.Cities;
		for (int i = 0; i < cities.Count; i++)
		{
			var city = cities[i];
			if (city == null)
			{
				continue;
			}
			long dx = city.Position.X - x;
			long dz = city.Position.Z - z;
			long distance = dx * dx + dz * dz;
			if (distance < bestDistance)
			{
				bestDistance = distance;
				best = city;
			}
		}
		if (best != null && bestDistance <= (long)PositionTolerance * PositionTolerance)
		{
			Session.Current.Absent.Remove(hostCityId);
			if (!Session.Current.HostToLocal.TryGetValue(hostCityId, out var known) || known != best.Id)
			{
				// прежний локальный город этого города хоста уходит: снять его обратную запись, если она ещё наша
				// (её мог перехватить другой город хоста, столкнувшийся с тем же локальным в допуске)
				if (Session.Current.LocalToHost.TryGetValue(known, out var claimedBy) && claimedBy == hostCityId)
				{
					Session.Current.LocalToHost.Remove(known);
				}
				Session.Current.HostToLocal[hostCityId] = best.Id;
				// при столкновении двух городов хоста за один локальный обратная запись остаётся за тем, кто последним
				// изменил привязку; Find по прямой карте при этом по-прежнему работает для обоих, как и до обратной карты
				Session.Current.LocalToHost[best.Id] = hostCityId;
				if (best.Id != hostCityId)
				{
					MpLog.Info($"CITY-MAP: город хоста {hostCityId} -> локальный {best.Id} ({best.Name})");
				}
			}
			return;
		}
		// такого города по координатам здесь нет (регион ещё не открыт у нас): прежняя привязка по номеру неверна
		if (Session.Current.HostToLocal.TryGetValue(hostCityId, out var stale))
		{
			Session.Current.HostToLocal.Remove(hostCityId);
			if (Session.Current.LocalToHost.TryGetValue(stale, out var claimedBy) && claimedBy == hostCityId)
			{
				Session.Current.LocalToHost.Remove(stale);
			}
		}
		if (Session.Current.Absent.Add(hostCityId))
		{
			MpLog.Info($"CITY-MAP: города хоста {hostCityId} @ {x},{z} нет в этом мире (регион не открыт?)");
		}
	}
}
