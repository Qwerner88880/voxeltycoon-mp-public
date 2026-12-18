using System;
using System.Collections.Generic;

namespace VoxelTycoonMP.Net;

// Какой компании принадлежит маршрут (режим раздельных компаний).
public static class RouteOwnership
{
	private static readonly object Gate = new();

	private static readonly Dictionary<int, string> Owners = new();

	private static bool _legacyWarned;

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
			Owners[routeId] = companyGuid;
		}
		MpLog.Dbg($"ROUTE-OWN set route={routeId} company={CompanyShort(companyGuid)} ({why})");
	}

	public static string RawOwnerOf(int routeId)
	{
		lock (Gate)
		{
			return Owners.TryGetValue(routeId, out string owner) ? owner : null;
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
			warn = !_legacyWarned;
			_legacyWarned = true;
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
			Owners.Remove(routeId);
		}
	}

	public static void Clear()
	{
		lock (Gate)
		{
			Owners.Clear();
			_legacyWarned = false;
		}
	}

	public static List<KeyValuePair<int, string>> Snapshot()
	{
		lock (Gate)
		{
			return new List<KeyValuePair<int, string>>(Owners);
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
			Owners.Clear();
			foreach (var loadedEntry in loaded)
			{
				Owners[loadedEntry.Key] = loadedEntry.Value;
			}
			_legacyWarned = false;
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
