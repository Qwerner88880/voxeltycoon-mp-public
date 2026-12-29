using System;
using System.Collections.Generic;

namespace VoxelTycoonMP.Net;

// Какой компании принадлежит маршрут (режим раздельных компаний).
public static class RouteOwnership
{
	private static readonly object Gate = new();

	private sealed class State
	{
		public readonly Dictionary<int, string> Owners = new();

		public bool LegacyWarned;
	}

	private static readonly PartyData<State> Party = new(Gate);

	public static void Set(int routeId, string companyGuid, string why)
	{
		if (routeId == 0)
		{
			return;
		}
		if (string.IsNullOrEmpty(companyGuid))
		{
			// раньше — тихий no-op: маршрут оставался без записи, а владение «терялось»
			MpLog.Error($"ROUTE-OWN set route={routeId} with UNRESOLVED actor ({why}) — запись пропущена");
			return;
		}
		lock (Gate)
		{
			Party.Current.Owners[routeId] = companyGuid;
		}
		MpLog.Dbg($"ROUTE-OWN set route={routeId} company={CompanyShort(companyGuid)} ({why})");
	}

	public static string RawOwnerOf(int routeId)
	{
		lock (Gate)
		{
			return Party.Current.Owners.TryGetValue(routeId, out string owner) ? owner : null;
		}
	}

	public static string OwnerOf(int routeId)
	{
		string owner = RawOwnerOf(routeId);
		if (owner != null)
		{
			return owner;
		}
		// легаси-маршрут без записи владения: в coop фолбэк на главную СЕМАНТИЧЕСКИ ВЕРЕН
		// (единая компания), а вот в separate он был fail-open — открывал редактирование
		// чужих маршрутов акторам главной компании. В separate — null = проверка прав отказывает.
		if (!CompanyRegistry.IsSeparate)
		{
			return CompanyRegistry.MainRecord?.Guid;
		}
		// флаг — общее состояние класса: читаем/ставим только под Gate (как Owners),
		// сам лог — вне лока, чтобы не держать Gate за ввод-вывод
		bool warn;
		lock (Gate)
		{
			warn = !Party.Current.LegacyWarned;
			Party.Current.LegacyWarned = true;
		}
		if (warn)
		{
			MpLog.Info($"ROUTE-OWN legacy route {routeId} without owner (separate) — permission checks DENY (null)");
		}
		return null;
	}

	public static void Forget(int routeId)
	{
		lock (Gate)
		{
			Party.Current.Owners.Remove(routeId);
		}
	}

	// Маршруты компаний, которых в реестре больше нет (слияние в общую игру), — главной:
	// запись с номером исчезнувшей компании запрещала гостю править маршрут, который у всех общий
	public static int InheritVanished()
	{
		// реестр компаний читается до своего лока, как в ContractRegistry.AnnulForVanishedCompanies
		string mainGuid = CompanyRegistry.MainRecord?.Guid;
		if (string.IsNullOrEmpty(mainGuid))
		{
			return 0;
		}
		var known = new HashSet<string>();
		foreach (var company in CompanyRegistry.Companies)
		{
			known.Add(company.Guid);
		}
		var inherited = new List<int>();
		lock (Gate)
		{
			foreach (var route in Party.Current.Owners)
			{
				if (!known.Contains(route.Value))
				{
					inherited.Add(route.Key);
				}
			}
			foreach (int routeId in inherited)
			{
				Party.Current.Owners[routeId] = mainGuid;
			}
		}
		if (inherited.Count > 0)
		{
			MpLog.Info($"ROUTE-OWN {inherited.Count} route(s) of vanished companies now belong to the main company");
		}
		return inherited.Count;
	}

	public static void Clear()
	{
		Party.Reset();
	}

	public static List<KeyValuePair<int, string>> Snapshot()
	{
		lock (Gate)
		{
			return new List<KeyValuePair<int, string>>(Party.Current.Owners);
		}
	}

	public static void LoadFrom(List<KeyValuePair<int, string>> owners)
	{
		lock (Gate)
		{
			// validate-then-swap одним локом (как CompanyRegions/CompanyResearch.LoadFrom):
			// строим новый словарь полностью и только при успехе заменяем текущее состояние.
			// Раньше Clear() сносил Owners до заполнения под вторым локом — читатель
			// между локами видел пустую карту (в coop — фолбэк на main, в separate — deny)
			var loaded = new Dictionary<int, string>();
			if (owners != null)
			{
				foreach (var owner in owners)
				{
					loaded[owner.Key] = owner.Value;
				}
			}
			Party.Current.Owners.Clear();
			foreach (var loadedEntry in loaded)
			{
				Party.Current.Owners[loadedEntry.Key] = loadedEntry.Value;
			}
			Party.Current.LegacyWarned = false;
		}
	}

	private static string CompanyShort(string guid)
	{
		if (!string.IsNullOrEmpty(guid))
		{
			return guid.Substring(0, Math.Min(8, guid.Length));
		}
		return "?";
	}
}
