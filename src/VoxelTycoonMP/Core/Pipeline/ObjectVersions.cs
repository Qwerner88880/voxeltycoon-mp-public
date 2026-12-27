using System;
using System.Collections.Generic;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Версии объектов мира на хосте: команда клиента, опиравшаяся на устаревшее состояние, отклоняется как «нужно обновить».
public static class ObjectVersions
{
	// Номер версии и чьи правки подняли её последними: Author менял объект подряд, начиная с версии Before
	private static readonly Dictionary<string, (ulong Number, string Author, ulong Before)> _versions = new();

	private static readonly Dictionary<string, ulong> _clientCache = new();

	public static IEnumerable<string> Keys => _versions.Keys;

	public static ulong Get(string key)
	{
		return _versions.TryGetValue(key, out var version) ? version.Number : 0;
	}

	// internal: в продуктовом коде вызываются только внутри этого файла
	// (BumpAll/ClientApply/EnrichWithVersions); внешний потребитель — patchtest (InternalsVisibleTo)
	internal static void Bump(string key, string author = null)
	{
		_versions.TryGetValue(key, out var version);
		bool sameAuthor = !string.IsNullOrEmpty(author) && version.Author == author;
		_versions[key] = (version.Number + 1, author, sameAuthor ? version.Before : version.Number);
	}

	/// <summary>Заявленная версия не устарела для автора: она текущая либо с тех пор зону менял только
	/// он сам. Одна дорога гостя — это снос каждого куска и дерева на пути плюс стройка, и все команды
	/// уходят с одной версией зоны. Пока свои же правки считались чужими, каждый круг needs-refresh
	/// пропускал одну команду, три повтора кончались, и дорога с четырьмя помехами терялась.</summary>
	internal static bool IsCurrentFor(string key, ulong expected, string author)
	{
		_versions.TryGetValue(key, out var version);
		return expected == version.Number
			|| (expected < version.Number && !string.IsNullOrEmpty(author)
				&& version.Author == author && expected >= version.Before);
	}

	public static void BumpAll(IEnumerable<string> keys, string author = null)
	{
		try
		{
			foreach (string key in keys)
			{
				Bump(key, author);
			}
		}
		catch (Exception ex)
		{
			// частичный Bump = консервативные ложные notfound/mismatch (needs-refresh),
			// но исключение наружу рвало бы поток операций целиком
			MpLog.Error($"ObjectVersions.BumpAll failed mid-way: {ex.Message}");
		}
	}

	public static string ZoneKey(int x, int z)
	{
		// >>4 = floor-деление на 16: целочисленное / округляет к нулю, и координаты
		// -8 и +8 попадали в одну «зону 0» — коллизия версионирования у начала координат
		return $"Z:{x >> 4},{z >> 4}";
	}

	internal static void Clear()
	{
		_versions.Clear();
	}

	// Парность с бампом: клиент заявляет версии этих зон (EnrichWithVersions),
	// поэтому применитель типа обязан заносить их ZoneKey в ActualTouched через
	// NoteTouched — зоны BuildIntent (центр/препятствия/flatten-тройки) отмечает
	// HandleCase_BuildIntent, flatten-четвёрки TerrainEditIntent — свой хендлер.
	// Зона в наборе без NoteTouched у применителя = вакуумная заявка: версию никто
	// не поднимает, и пересечение правок ловит лишь apply-валидация, не needs-refresh.
	public static HashSet<string> PlannedTouchedOf(NetMessage msg)
	{
		var keys = new HashSet<string>();
		if (msg == null)
		{
			return keys;
		}
		try
		{
			// зона msg.X/msg.Z — ТОЛЬКО для типов с реальной точечной
			// мутацией. Раньше добавлялась безусловно: у займа/фонда/апгрейда
			// штаба X=Z=0 → в плановый набор попадала зона «0,0»; после стройки
			// у начала карты клиент держал её ненулевую версию, и следующее
			// БЕСКООРДИНАТНОЕ действие ловило ложный needs-refresh
			if (TypeHasLocation(msg.Type))
			{
				AddZoneOf(keys, msg.X, msg.Z);
			}
			if (msg.Obstacles != null)
			{
				for (int i = 0; i < msg.Obstacles.Length; i++)
				{
					AddZoneOf(keys, msg.Obstacles[i].X, msg.Obstacles[i].Z);
				}
			}
			if (msg.TrackSegments != null)
			{
				for (int i = 0; i < msg.TrackSegments.Length; i++)
				{
					AddZoneOf(keys, msg.TrackSegments[i].X, msg.TrackSegments[i].Z);
				}
			}
			if (msg.RemovedSegments != null)
			{
				for (int i = 0; i < msg.RemovedSegments.Length; i++)
				{
					AddZoneOf(keys, msg.RemovedSegments[i].X, msg.RemovedSegments[i].Z);
				}
			}
			if (msg.DepotRef != null)
			{
				AddZoneOf(keys, msg.DepotRef.X, msg.DepotRef.Z);
			}
			if (msg.VehicleIds != null)
			{
				for (int i = 0; i < msg.VehicleIds.Length; i++)
				{
					keys.Add($"S:{msg.VehicleIds[i]}");
					keys.Add($"C:{msg.VehicleIds[i]}");
				}
			}
			if (msg.VehicleId != 0)
			{
				keys.Add($"S:{msg.VehicleId}");
				keys.Add($"C:{msg.VehicleId}");
			}
			if (msg.Vehicle != null)
			{
				keys.Add($"C:{msg.Vehicle.Id}");
				keys.Add($"S:{msg.Vehicle.Id}");
			}
			if (msg.Route != null && msg.Route.VehicleIds != null)
			{
				for (int i = 0; i < msg.Route.VehicleIds.Length; i++)
				{
					keys.Add($"S:{msg.Route.VehicleIds[i]}");
				}
			}
			if (msg.FlattenTargets != null)
			{
				if (msg.Type == MsgType.TerrainEditIntent)
				{
					for (int i = 0; i + 3 < msg.FlattenTargets.Length; i += 4)
					{
						AddZoneOf(keys, msg.FlattenTargets[i + 1], msg.FlattenTargets[i + 3]);
					}
				}
				else
				{
					for (int index = 0; index + 2 < msg.FlattenTargets.Length; index += 3)
					{
						AddZoneOf(keys, msg.FlattenTargets[index], msg.FlattenTargets[index + 2]);
					}
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ObjectVersions.PlannedTouchedOf failed: {ex.Message}");
		}
		return keys;
	}

	internal static ulong ClientGet(string key)
	{
		if (!_clientCache.TryGetValue(key, out var version))
		{
			return 0;
		}
		return version;
	}

	public static void ClientApply(string[] keys, ulong[] values)
	{
		if (keys == null || values == null)
		{
			// задуманный сброс при Initialize(): раньше был тихим no-op — версии
			// переживали сессии и встречали новый мир со счётчиками старого
			Clear();
			_clientCache.Clear();
			return;
		}
		for (int i = 0; i < keys.Length && i < values.Length; i++)
		{
			_clientCache[keys[i]] = values[i];
		}
	}

	public static NetMessage EnrichWithVersions(NetMessage msg)
	{
		try
		{
			var touched = PlannedTouchedOf(msg);
			if (touched.Count == 0)
			{
				return msg;
			}
			var keys = new List<string>();
			var versions = new List<long>();
			foreach (string key in touched)
			{
				ulong version = ClientGet(key);
				if (version != 0)
				{
					keys.Add(key);
					versions.Add((long)version);
				}
			}
			if (keys.Count > 0)
			{
				msg.ExpectedKeys = keys.ToArray();
				msg.ExpectedVersions = versions.ToArray();
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ObjectVersions.EnrichWithVersions failed: {ex.Message}");
		}
		return msg;
	}

	private static void AddZoneOf(HashSet<string> keys, int x, int z)
	{
		int zoneX = x >> 4;
		int zoneZ = z >> 4;
		for (int i = -1; i <= 1; i++)
		{
			for (int j = -1; j <= 1; j++)
			{
				keys.Add($"Z:{zoneX + i},{zoneZ + j}");
			}
		}
	}

	/// <summary>Типы, чья мутация кодируется именно в msg.X/msg.Z (точечные).
	/// Остальные несут координаты в Obstacles/DepotRef/сегментах/FlattenTargets —
	/// эти ветки ниже и так добавляют нужные зоны; msg.X у них мусор (обычно 0).</summary>
	private static bool TypeHasLocation(MsgType type)
	{
		switch (type)
		{
			case MsgType.BuildIntent:
			case MsgType.TNTIntent:
				return true;
			default:
				return false;
		}
	}
}
