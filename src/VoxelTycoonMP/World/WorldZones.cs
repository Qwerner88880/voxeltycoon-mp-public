using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

/// <summary>Зональный отпечаток построек мира для сверки хост ↔ клиент.
/// Мир режется на квадраты 32×32 клетки; у каждого квадрата — сумма перемешанных ключей его
/// зданий (порядок не важен, дубликаты не гасят друг друга, как у XOR). Корень = сумма зон.
/// В сверку входят только здания, которыми управляют команды мода: деревья, декорации и
/// городские здания живут симуляцией игры и у хоста и клиента законно различаются.</summary>
internal static class WorldZones
{
	public const int ZoneSize = 32;

	public struct Acc
	{
		public ulong Sum;

		public int Count;
	}

	// метка ключа пути, который у хоста принадлежит городу: гость такой кусок не сносит
	private const string CityMark = "~";

	/// <summary>Вынимает из набора хоста помеченные городские ключи — они не «отсутствующие здания».</summary>
	public static HashSet<string> TakeCityKeys(HashSet<string> hostKeys)
	{
		var city = new HashSet<string>();
		foreach (string key in hostKeys)
		{
			if (key.StartsWith(CityMark, StringComparison.Ordinal))
			{
				city.Add(key.Substring(CityMark.Length));
			}
		}
		hostKeys.RemoveWhere(key => key.StartsWith(CityMark, StringComparison.Ordinal));
		return city;
	}

	// кусок есть у хоста, но уже городской: локальный больше не участвует в сверке
	public static bool TakenByHostCity(Building local, HashSet<string> cityKeys)
	{
		if (cityKeys.Count == 0 || !(local is Track) || !cityKeys.Contains(StringKey(local)))
		{
			return false;
		}
		WorldSyncClient.MarkHostCityTrack(local);
		return true;
	}

	// путь города в списке хоста: не здание для сверки, а запрет его сносить
	public static string CityKey(Building building)
	{
		return building is Track && building.IsBuilt && building.City != null ? CityMark + StringKey(building) : null;
	}

	public static bool IsTracked(Building building)
	{
		// Парентленные куски путей (embedded-дети депо/станций) — часть родительского
		// здания, а не самостоятельные здания сверки: хост строит их детьми от игры,
		// гость достраивает standalone и парентит к депо (EnsureEmbeddedTracksBuilt).
		// Без исключения множества сторон расходились на embedded-кусках
		// (tracked Δ1 и лишние свободные концы у гостя, прогон city1 20261211-163624).
		if (building == null || !building.IsBuilt || building is Plant || building is Decoration
			|| (building is Track && building.Parent != null)
			|| WorldSyncClient.IsHostCityTrack(building))
		{
			return false;
		}
		try
		{
			// штаб-квартира приписана к городу, но ставит её игрок: без сверки потерянная не вернулась бы до перезахода
			return building.City == null || building is Headquarters;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("WorldZones.IsTracked", swallowed);
			return true;
		}
	}

	private static int FloorDiv(int value, int divisor)
	{
		int quotient = value / divisor;
		return value % divisor < 0 ? quotient - 1 : quotient;
	}

	public static int ZoneKey(int x, int z)
	{
		return (FloorDiv(x, ZoneSize) + 1024) * 4096 + (FloorDiv(z, ZoneSize) + 1024);
	}

	public static (int ZoneX, int ZoneZ) ZoneCoords(int zoneKey)
	{
		return (zoneKey / 4096 - 1024, zoneKey % 4096 - 1024);
	}

	public static ulong Mix(long value)
	{
		unchecked
		{
			ulong x = (ulong)value + 0x9E3779B97F4A7C15UL;
			x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
			x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
			return x ^ (x >> 31);
		}
	}

	public static long KeyOf(Building building)
	{
		unchecked
		{
			long key = building.AssetId;
			key = key * 31 + building.Position.X;
			key = key * 31 + building.Position.Y;
			key = key * 31 + building.Position.Z;
			key = key * 31 + (int)building.Rotation;
			return key;
		}
	}

	public static string StringKey(Building building)
	{
		return $"{building.AssetId}@{building.Position.X},{building.Position.Y},{building.Position.Z},{(int)building.Rotation}";
	}

	/// <summary>Один проход по зданиям: заполняет карту зон, возвращает корень и число зданий.</summary>
	public static void Scan(Dictionary<int, Acc> zones, out ulong root, out int count)
	{
		zones.Clear();
		root = 0;
		count = 0;
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		unchecked
		{
			for (int i = 0; i < buildings.Count; i++)
			{
				var building = buildings[i];
				if (!IsTracked(building))
				{
					continue;
				}
				int zone = ZoneKey(building.Position.X, building.Position.Z);
				zones.TryGetValue(zone, out var acc);
				ulong mixed = Mix(KeyOf(building));
				acc.Sum += mixed;
				acc.Count++;
				zones[zone] = acc;
				root += mixed;
				count++;
			}
		}
	}

	/// <summary>Ключи (строкой) зданий в перечисленных зонах.</summary>
	public static List<string> KeysInZones(HashSet<int> zoneKeys)
	{
		var keys = new List<string>();
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < buildings.Count; i++)
		{
			var building = buildings[i];
			if (building == null || !zoneKeys.Contains(ZoneKey(building.Position.X, building.Position.Z)))
			{
				continue;
			}
			string key = IsTracked(building) ? StringKey(building) : CityKey(building);
			if (key != null)
			{
				keys.Add(key);
			}
		}
		return keys;
	}
}

/// <summary>Счётчики и статус сверки мира: для итога в логе и строки в окне «Игроки».</summary>
internal static class WorldSyncStats
{
	// забывается вместе с сетевой игрой: поле в State отдельно сбрасывать не нужно
	internal sealed class State
	{
		public int BeatsSent;

		public int BeatsReceived;

		public int Mismatches;

		public int VectorRequests;

		public int ZoneKeyRequests;

		public int ZonesReconciled;

		public int Removed;

		public int MissingRequested;

		public int FullFallbacks;

		public int Recoveries;

		public int DifferingZones;

		public bool Diverged;

		public bool Stuck;

		public float LastSummaryAt;
	}

	private static readonly SessionData<State> Session = new();

	internal static State Current => Session.Current;

	public static void Reset()
	{
		Session.Reset();
	}

	public static string StatusText()
	{
		if (Current.Stuck)
		{
			return MpStrings.Get("mp_ws_stuck", Current.DifferingZones.ToString());
		}
		if (Current.Diverged)
		{
			return MpStrings.Get("mp_ws_fixing", Current.DifferingZones.ToString());
		}
		return MpStrings.Get("mp_ws_ok");
	}

	public static int StatusCode()
	{
		return Current.Stuck ? 2 : (Current.Diverged ? 1 : 0);
	}

	/// <summary>Раз в 5 минут — одна строка итога (хост и клиент).</summary>
	public static void LogSummaryIfDue(float now, bool isHost)
	{
		if (now - Current.LastSummaryAt < 300f)
		{
			return;
		}
		Current.LastSummaryAt = now;
		MpLog.Info(isHost
			? $"WORLD-SYNC summary(host): beats={Current.BeatsSent}"
			: $"WORLD-SYNC summary(client): beats={Current.BeatsReceived} mismatches={Current.Mismatches} vectors={Current.VectorRequests} "
				+ $"zoneRequests={Current.ZoneKeyRequests} zonesReconciled={Current.ZonesReconciled} removed={Current.Removed} "
				+ $"missingRequested={Current.MissingRequested} fullFallbacks={Current.FullFallbacks} recoveries={Current.Recoveries} "
				+ $"state={(Current.Stuck ? "STUCK" : Current.Diverged ? "fixing" : "ok")}");
	}
}
