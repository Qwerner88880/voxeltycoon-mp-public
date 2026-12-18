using System;
using System.Collections.Generic;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

/// <summary>Имена машин «по умолчанию» («Car #1», «Авто №1», «Zug 1») хранятся готовой строкой на языке того,
/// чей клиент создал машину, и расходились по сети как есть: в одном списке стояли «Авто №1» и «Car #1».
/// Теперь такие имена хранятся и пересылаются в языконезависимой форме («Car #N», «Train #N»), а показываются
/// на языке самого игрока: получение имени переводит каноническую форму в формат его локали.
/// Имена, придуманные игроком вручную, не трогаются: канонизируется только имя, посимвольно совпадающее
/// с дефолтным именем локали (для игрока его вид при этом не меняется).</summary>
public static class VehicleNames
{
	private static readonly string CanonicalCar = "Car #";

	private static readonly string CanonicalTrain = "Train #";

	private static readonly string CanonicalRoute = "Route #";

	// Кэш локализованных дефолтных имён: имя читается на каждом проходе по флоту/маршрутам (окно флота
	// перечитывает имена каждый кадр), а без кэша каждое чтение — это string.Format плюс промежуточные
	// строки. Ключ — само имя (записей не больше, чем имён когда-либо показано), Format — штамп локали:
	// смена языка (ReloadGame) создаёт новые строки форматов, и записи перезаписываются сами.
	private static readonly Dictionary<string, (string Format, string Value)> LocalizedNames = new();

	/// <summary>Имя маршрута по умолчанию («Route 5» / «Маршрут 5») → каноническое. Названия вида
	/// «Железная руда в Hood River East» собираются из локализованных частей и не трогаются.</summary>
	public static string CanonicalizeRoute(string name)
	{
		if (string.IsNullOrEmpty(name))
		{
			return name;
		}
		try
		{
			if (TryParseNumber(name, S.RouteN, out int routeNumber))
			{
				return CanonicalRoute + routeNumber;
			}
		}
		catch (Exception ex)
		{
			MpLog.Swallowed("VehicleNames.CanonicalizeRoute", ex);
		}
		return name;
	}

	public static string LocalizeRoute(string name)
	{
		if (string.IsNullOrEmpty(name) || !name.StartsWith(CanonicalRoute, StringComparison.Ordinal))
		{
			return name;
		}
		try
		{
			return LocalizeDefault(name, (string)S.RouteN, CanonicalRoute);
		}
		catch (Exception ex)
		{
			MpLog.Swallowed("VehicleNames.LocalizeRoute", ex);
		}
		return name;
	}

	/// <summary>Имя в сетевой/хранимой форме: дефолтное имя текущей локали → каноническое.</summary>
	public static string Canonicalize(string name)
	{
		if (string.IsNullOrEmpty(name))
		{
			return name;
		}
		try
		{
			if (TryParseNumber(name, S.CarNo, out int carNumber))
			{
				return CanonicalCar + carNumber;
			}
			if (TryParseNumber(name, S.TrainNo, out int trainNumber))
			{
				return CanonicalTrain + trainNumber;
			}
		}
		catch (Exception ex)
		{
			MpLog.Swallowed("VehicleNames.Canonicalize", ex);
		}
		return name;
	}

	/// <summary>Каноническое имя → дефолтное имя текущей локали игрока; остальное как есть.</summary>
	public static string Localize(string name)
	{
		if (string.IsNullOrEmpty(name))
		{
			return name;
		}
		try
		{
			// локализуется только точный канон «Car #N»/«Train #N»; «Car #01» показывается как введено (029-F3)
			if (name.StartsWith(CanonicalCar, StringComparison.Ordinal))
			{
				return LocalizeDefault(name, (string)S.CarNo, CanonicalCar);
			}
			if (name.StartsWith(CanonicalTrain, StringComparison.Ordinal))
			{
				return LocalizeDefault(name, (string)S.TrainNo, CanonicalTrain);
			}
		}
		catch (Exception ex)
		{
			MpLog.Swallowed("VehicleNames.Localize", ex);
		}
		return name;
	}

	// Локализация дефолтного имени с кэшем: значение — чистая функция от (имя, формат), поэтому
	// кэшируются и «промахи» (кастомное «Car #01» возвращается как введено — 029-F3). Штамп формата
	// отсекает протухшие записи после смены языка: новая локаль даёт новые экземпляры строк форматов.
	private static string LocalizeDefault(string name, string format, string canonical)
	{
		if (LocalizedNames.TryGetValue(name, out var cached) && ReferenceEquals(cached.Format, format))
		{
			return cached.Value;
		}
		string value = name;
		if (int.TryParse(name.Substring(canonical.Length), out int number)
			&& string.Equals(name, canonical + number, StringComparison.Ordinal))
		{
			value = string.Format(format, number);
		}
		LocalizedNames[name] = (format, value);
		return value;
	}

	// «Авто №{0}» против «Авто №12» → 12. Дефолтным имя считается, только если оно посимвольно
	// совпадает с string.Format(format, N) — игра генерирует имена именно так, а введённые
	// вручную вариации («Zug #007», «Авто № 1») остаются нетронутыми (029-F3).
	private static bool TryParseNumber(string name, string format, out int number)
	{
		number = 0;
		int slot = format.IndexOf("{0}", StringComparison.Ordinal);
		if (slot < 0)
		{
			return false;
		}
		string prefix = format.Substring(0, slot);
		string suffix = format.Substring(slot + 3);
		if (name.Length <= prefix.Length + suffix.Length
			|| !name.StartsWith(prefix, StringComparison.Ordinal)
			|| !name.EndsWith(suffix, StringComparison.Ordinal))
		{
			return false;
		}
		return int.TryParse(name.Substring(prefix.Length, name.Length - prefix.Length - suffix.Length), out number)
			&& string.Equals(name, string.Format(format, number), StringComparison.Ordinal);
	}
}

[HarmonyPatch(typeof(Vehicle), "set_Name")]
public static class Vehicle_SetNameCanonical_Patch
{
	private static void Prefix(ref string value)
	{
		value = VehicleNames.Canonicalize(value);
	}
}

[HarmonyPatch(typeof(Vehicle), "get_Name")]
public static class Vehicle_GetNameLocalized_Patch
{
	private static void Postfix(ref string __result)
	{
		__result = VehicleNames.Localize(__result);
	}
}

// Четыре класса по единой схеме {Тип}_{член}{Canonical|Localized}. Суффикс роли обязателен и у машин:
// «голое» имя VehicleRoute_SetName_Patch уже занято сетевым Postfix-патчем переименования
// (VehicleRoute_SetName_Patch.cs).
[HarmonyPatch(typeof(VehicleRoute), "set_Name")]
public static class VehicleRoute_SetNameCanonical_Patch
{
	private static void Prefix(ref string value)
	{
		value = VehicleNames.CanonicalizeRoute(value);
	}
}

[HarmonyPatch(typeof(VehicleRoute), "get_Name")]
public static class VehicleRoute_GetNameLocalized_Patch
{
	private static void Postfix(ref string __result)
	{
		__result = VehicleNames.LocalizeRoute(__result);
	}
}
