using System;
using System.IO;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Сверка загруженного мира с миром хоста. Файл сейва у гостя тот же, но земля, до которой
/// никто не дошёл, в нём не лежит — её строит генератор, и с другими файлами игры она выходит другой:
/// у хоста лес, у гостя пустыня. Хост вместе с оффером шлёт образцы земли по сетке и число построек
/// на момент сохранения; гость сверяет их сразу после загрузки, до начала игры.
/// Правки игроков в образцы не попадают: берётся земля генератора, а не нынешняя.</summary>
internal sealed class WorldCheck
{
	private const int Step = 100;

	private const int Radius = 10;

	private const int Side = Radius * 2 + 1;

	private const byte Format = 1;

	// биом, высота и цвет покрова каждой точки
	private const int ValuesPerPoint = 3;

	internal const int Points = Side * Side;

	// Расчёт с дробными числами на другой машине может дать соседнюю высоту на границе биомов;
	// другие биомы меняют куда больше
	private const int AllowedPoints = Points / 10;

	private const int AllowedHeight = 1;

	private const int AllowedColor = 8;

	private readonly int[] _land;

	private readonly int _buildings;

	private readonly long _buildingsHash;

	internal WorldCheck(int[] land, int buildings, long buildingsHash)
	{
		_land = land;
		_buildings = buildings;
		_buildingsHash = buildingsHash;
	}

	/// <summary>Чем миры отличаются; обе отметки сняты — миры одинаковы.</summary>
	internal struct Difference
	{
		public bool Land;

		public bool Buildings;

		public string Details;

		public bool Any => Land || Buildings;

		// земля важнее: из-за неё чужие постройки повисают в воздухе
		public string MessageKey => Land ? "mp_world_differs_land" : "mp_world_differs_buildings";
	}

	/// <summary>Снимок открытого мира (главный поток); null — снять не удалось, сверки не будет.</summary>
	internal static WorldCheck Capture()
	{
		try
		{
			var world = Manager<WorldManager>.Current;
			var land = new int[Points * ValuesPerPoint];
			int index = 0;
			for (int x = -Radius; x <= Radius; x++)
			{
				for (int z = -Radius; z <= Radius; z++)
				{
					var point = new Xz(x * Step, z * Step);
					var cover = world.GetOriginalCoverColor(point);
					land[index++] = unchecked((int)PositionBinary.Fnv1a(GameBiomes.Uri(world.GetBiome(point))));
					land[index++] = world.GetOriginalHeight(point);
					land[index++] = cover.r | (cover.g << 8) | (cover.b << 16);
				}
			}
			CountBuildings(out int buildings, out long hash);
			return new WorldCheck(land, buildings, hash);
		}
		catch (Exception ex)
		{
			MpLog.Error($"WORLD-CHECK: мир не снят, сверки не будет: {ex.Message}");
			return null;
		}
	}

	private static void CountBuildings(out int count, out long hash)
	{
		count = 0;
		hash = 0;
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < buildings.Count; i++)
		{
			var building = buildings[i];
			if (building == null || !building.IsBuilt || building is Plant || building is Decoration
				|| building is Track && building.Parent != null)
			{
				continue;
			}
			count++;
			hash = unchecked(hash + (long)WorldZones.Mix(WorldZones.KeyOf(building)));
		}
	}

	internal string Serialize()
	{
		using var stream = new MemoryStream();
		using (var writer = new BinaryWriter(stream))
		{
			writer.Write(Format);
			writer.Write(_buildings);
			writer.Write(_buildingsHash);
			foreach (int value in _land)
			{
				writer.Write(value);
			}
		}
		return Convert.ToBase64String(stream.ToArray());
	}

	/// <summary>null — сверять не с чем: снимка нет или он не того вида.</summary>
	internal static WorldCheck Parse(string text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return null;
		}
		try
		{
			byte[] bytes = Convert.FromBase64String(text);
			using var reader = new BinaryReader(new MemoryStream(bytes));
			if (bytes.Length != 13 + Points * ValuesPerPoint * 4 || reader.ReadByte() != Format)
			{
				MpLog.Info($"WORLD-CHECK: снимок хоста не того вида ({bytes.Length}B) — сверка пропущена");
				return null;
			}
			int buildings = reader.ReadInt32();
			long hash = reader.ReadInt64();
			var land = new int[Points * ValuesPerPoint];
			for (int i = 0; i < land.Length; i++)
			{
				land[i] = reader.ReadInt32();
			}
			return new WorldCheck(land, buildings, hash);
		}
		catch (Exception ex)
		{
			MpLog.Error($"WORLD-CHECK: снимок хоста не прочитан, сверки не будет: {ex.Message}");
			return null;
		}
	}

	internal Difference CompareWith(WorldCheck host)
	{
		int biomes = 0;
		int heights = 0;
		int colors = 0;
		int points = 0;
		for (int i = 0; i < _land.Length; i += ValuesPerPoint)
		{
			bool biome = _land[i] != host._land[i];
			bool height = Math.Abs(_land[i + 1] - host._land[i + 1]) > AllowedHeight;
			bool color = ColorDistance(_land[i + 2], host._land[i + 2]) > AllowedColor;
			biomes += biome ? 1 : 0;
			heights += height ? 1 : 0;
			colors += color ? 1 : 0;
			points += biome || height || color ? 1 : 0;
		}
		int buildings = _buildings - host._buildings;
		return new Difference
		{
			Land = points > AllowedPoints,
			// единичные отличия построек находит и правит обычная сверка во время игры
			Buildings = Math.Abs(buildings) > Math.Max(5, host._buildings / 50),
			Details = $"земля: отличаются {points} из {Points} точек (биом {biomes}, высота {heights}, цвет {colors}); "
				+ $"построек {_buildings}, у хоста {host._buildings}"
				+ (buildings == 0 && _buildingsHash != host._buildingsHash ? " (число то же, набор другой)" : "")
		};
	}

	private static int ColorDistance(int a, int b)
	{
		int distance = 0;
		for (int shift = 0; shift <= 16; shift += 8)
		{
			distance = Math.Max(distance, Math.Abs(((a >> shift) & 0xFF) - ((b >> shift) & 0xFF)));
		}
		return distance;
	}
}
