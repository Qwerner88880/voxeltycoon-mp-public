using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Cities;
using VoxelTycoon.Electricity;
using VoxelTycoon.Generators;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoon.Tracks.Pipes;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

/// <summary>Схематичная карта: текстура на весь сгенерированный мир, 1 пиксель = 1 клетка.
/// Заменяет покадровый рендер служебной камерой (синхронный Camera.Render ~10мс, каша из
/// вокселей при отдалении): текстура строится один раз по кускам за несколько кадров,
/// дальше перекрашиваются только клетки, которые игра пометила изменёнными
/// (MarkVoxelDirty — рельеф/покров, SetBuildingList — постройки). Пан/зум карты — только
/// uvRect, без рендера вообще.
///
/// ВАЖНО: публичные WorldManager.GetHeight/GetVoxel и CoverManager.GetRenderColor НЕ
/// чистые — они создают чанки и кэшируют значения в словари, которые пишутся в сейв.
/// Поэтому здесь только чтение приватных словарей (TryGetValue) + чистые методы
/// генератора для нетронутых клеток — ровно та логика, которой их заполнила бы игра.</summary>
internal static class MapSchematic
{
	private enum Kind : byte
	{
		None,
		Plant,
		Pipe,
		Road,
		Rail,
		City,
		Company,
		Station,
		Depot
	}

	private const int Margin = 8;

	private const int MaxTexSide = 2048;

	private const float BuildBudgetMs = 4f;

	// заливка текстуры в GPU — самая дорогая операция карты (SetPixels32 + Apply на всю текстуру);
	// при непрерывных правках (инструмент постройки, терраформ) она шла каждые 0,4 с и давала микролаги
	private const float ApplyInterval = 1.2f;

	// правки мира сначала «успокаиваются»: пока они сыплются подряд (превью постройки/выравнивания),
	// карту не пересчитываем — пересчёт идёт один раз, когда поток правок затих. Окно отсчитывается
	// от первой правки пачки (NoteCell): непрерывный поток правок (рост травы, призрак инструмента
	// на неровной земле) иначе не давал окну закрыться никогда, и карта переставала обновляться
	private const float QuietBeforeProcess = 0.35f;

	private static float _lastNoteAt = -10f;

	// до 64 поисков по сетке построек на клетку — держим кадр в пределах ~1-2 мс
	private const int DirtyPerFrame = 400;

	private static readonly Color32 Background = new(24, 28, 34, 255);

	private static readonly Color32 WaterColor = new(58, 110, 158, 255);

	private static readonly Color32 PlantColor = new(40, 82, 38, 255);

	private static readonly Color32 PipeColor = new(140, 140, 150, 255);

	private static readonly Color32 RoadColor = new(206, 204, 194, 255);

	private static readonly Color32 RailColor = new(52, 50, 56, 255);

	private static readonly Color32 CityColor = new(214, 150, 112, 255);

	private static readonly Color32 CompanyColor = new(136, 118, 170, 255);

	private static readonly Color32 StationColor = new(80, 190, 245, 255);

	private static readonly Color32 DepotColor = new(255, 158, 64, 255);

	public static Texture2D Texture { get; private set; }

	public static int OriginX { get; private set; }

	public static int OriginZ { get; private set; }

	public static int Width { get; private set; }

	public static int Height { get; private set; }

	/// <summary>Текстура полностью построена хотя бы раз — можно показывать вместо рендера.</summary>
	public static bool Ready { get; private set; }

	private static sbyte[] _heights;

	private static Color32[] _base;

	private static byte[] _region;

	private static byte[] _kind;

	private static Color32[] _pixels;

	// скретч ScanAllBuildings (высота текущего лидера клетки): кэшируется между
	// ребилдами, как буферы выше, — смена сигнатуры регионов не аллоцирует заново
	// до 4 МБ транзиентной памяти
	private static sbyte[] _scanTopY;

	private static int _buildRow;

	private static int _composeRow;

	private static bool _building;

	private static bool _pixelsDirty;

	// мип-цепочка отстала от уровня 0 (заливка прошла в Point-режиме без её пересчёта)
	private static bool _mipsStale;

	private static bool _pendingReady;

	private static float _nextApplyAt;

	private static int _regionSignature = -1;

	private static float _nextRegionCheckAt;

	private static float _nextClampWarnAt;

	private static float _nextFieldsWarnAt;

	private static readonly HashSet<long> _dirty = new();

	private static readonly List<long> _dirtyBatch = new();

	private static readonly Stopwatch _sw = new();

	private static bool _hooksLive;

	// приватное состояние игры, только чтение
	private static readonly FieldInfo _fHeights = typeof(WorldManager).GetField("_heights", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo _fVoxels = typeof(WorldManager).GetField("_voxels", BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo _fBuildings = typeof(WorldManager).GetField("_buildings",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo _fGenerator = typeof(WorldManager).GetField("_generator",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo _fPatches = typeof(CoverManager).GetField("_patches", BindingFlags.Instance | BindingFlags.NonPublic);

	// С 25.12.2026 значение словаря — приватный ColumnHeights { Ground, Surface };
	// тип нельзя назвать напрямую, поэтому читаем Surface через generic-надстройку.
	private static HeightTable _wHeights;

	private static Dictionary<Xyz, Voxel> _wVoxels;

	private static Dictionary<Xyz, object> _wBuildings;

	private static IWorldGenerator _gen;

	// живой просмотр приватного словаря покрова игры; Patch — private struct игры,
	// поэтому доступ через generic-надстройку PatchTable ниже (без бокса ключа и значения)
	private static PatchTable _patches;

	/// <summary>Хук Harmony: WorldManager.MarkVoxelDirty (рельеф, покров, вода).</summary>
	public static void NoteVoxelDirty(Xz xz)
	{
		NoteCell(xz.X, xz.Z);
	}

	/// <summary>Хук Harmony: WorldManager.SetBuildingList (постройка/снос на клетке).</summary>
	public static void NoteBuildingsChanged(Xyz xyz)
	{
		NoteCell(xyz.X, xyz.Z);
	}

	// Время отмечается у первой правки пачки, пока очередь пуста, а не у каждой правки:
	// при потоке правок чаще, чем раз в окно тишины, очередь не разбиралась вовсе
	private static void NoteCell(int x, int z)
	{
		if (!_hooksLive)
		{
			return;
		}
		if (_dirty.Count == 0)
		{
			_lastNoteAt = Time.unscaledTime;
		}
		_dirty.Add(Key(x, z));
	}

	/// <summary>visible — показана ли карта (мини или полная): без неё текстура не
	/// заливается в GPU, но постройка и учёт изменений идут.</summary>
	public static void Tick(bool visible)
	{
		try
		{
			var world = Manager<WorldManager>.Current;
			if (world == null)
			{
				return;
			}
			if (Time.unscaledTime >= _nextRegionCheckAt)
			{
				_nextRegionCheckAt = Time.unscaledTime + 5f;
				CheckRegions(world);
			}
			if (Texture == null)
			{
				return;
			}
			if (_building)
			{
				StepBuild();
			}
			else if (Time.unscaledTime - _lastNoteAt >= QuietBeforeProcess)
			{
				ProcessDirty();
			}
			// пока очередь правок не разобрана, заливку откладываем: одна заливка на пачку, а не на каждый кадр
			bool queueDrained = _dirty.Count == 0 || _building;
			if (visible && _pixelsDirty && Time.unscaledTime >= _nextApplyAt && (!_building || Ready) && queueDrained)
			{
				_nextApplyAt = Time.unscaledTime + ApplyInterval;
				_pixelsDirty = false;
				Texture.SetPixels32(_pixels);
				// мипы нужны только при трилинейной фильтрации (отдалённый вид); у резких пикселей они не
				// используются, а пересчёт мипов — заметная доля стоимости заливки. Пропустили —
				// помечаем цепочку протухшей, её пересчитает SetPixelsPerCell при возврате Trilinear
				bool mips = Texture.filterMode != FilterMode.Point;
				Texture.Apply(updateMipmaps: mips);
				_mipsStale = !mips;
				if (_pendingReady && !_building)
				{
					_pendingReady = false;
					Ready = true;
					MpLog.Info($"MAP schematic: готово ({Width}x{Height})");
				}
			}
		}
		catch (Exception ex)
		{
			// каждый сбой логируется (без once-only флага): из-за backoff'а ниже
			// они приходят не чаще раза в 5 с — поток не захламляется, а стойкая
			// ошибка не уходит в тишину после первой
			MpLog.Error($"MAP schematic: {ex}");
			Reset();
			// backoff: Reset обнуляет _nextRegionCheckAt, и стойкое исключение
			// замыкало покадровый цикл BeginBuild (Texture2D и шесть буферов,
			// до ~50 МБ, создавались и уничтожались каждый кадр). Повтор — не
			// раньше чем через 5 с
			_nextRegionCheckAt = Time.unscaledTime + 5f;
		}
	}

	/// <summary>uvRect для видимой области мира [minX..maxX]×[minZ..maxZ].</summary>
	public static Rect UvFor(float minX, float minZ, float maxX, float maxZ)
	{
		return new Rect((minX - OriginX) / Width, (minZ - OriginZ) / Height, (maxX - minX) / Width, (maxZ - minZ) / Height);
	}

	/// <summary>Резкие пиксели-воксели при приближении, мипы без ряби при отдалении.</summary>
	public static void SetPixelsPerCell(float screenPixelsPerCell)
	{
		if (Texture == null)
		{
			return;
		}
		var mode = screenPixelsPerCell >= 2.5f ? FilterMode.Point : FilterMode.Trilinear;
		if (Texture.filterMode != mode)
		{
			Texture.filterMode = mode;
			// возврат на Trilinear: пока были в Point, заливки не пересчитывали мипы —
			// иначе отдалённая карта показывала бы устаревший рельеф до следующей правки мира
			if (mode == FilterMode.Trilinear && _mipsStale)
			{
				_mipsStale = false;
				Texture.Apply(updateMipmaps: true);
			}
		}
	}

	public static void Reset()
	{
		_hooksLive = false;
		_dirty.Clear();
		_dirtyBatch.Clear();
		if (Texture != null)
		{
			UnityEngine.Object.Destroy(Texture);
			Texture = null;
		}
		Ready = false;
		_pendingReady = false;
		_building = false;
		_mipsStale = false;
		_heights = null;
		_base = null;
		_region = null;
		_kind = null;
		_pixels = null;
		_scanTopY = null;
		_regionSignature = -1;
		_nextRegionCheckAt = 0f;
		_wHeights = null;
		_wVoxels = null;
		_wBuildings = null;
		_gen = null;
		_patches = null;
	}

	private static long Key(int x, int z)
	{
		return ((long)x << 32) | (uint)z;
	}

	/// <summary>Сигнатура регионов (сколько видимых/открытых). Сменилась — пересобираем
	/// (новый видимый регион расширяет границы, открытие региона снимает затемнение).</summary>
	private static void CheckRegions(WorldManager world)
	{
		var regionManager = Manager<RegionManager>.Current;
		if (regionManager == null)
		{
			return;
		}
		var regions = regionManager.Regions.ToList();
		int visible = 0;
		int unlocked = 0;
		foreach (var region in regions)
		{
			if (region == null || region.State == RegionState.Hidden)
			{
				continue;
			}
			visible++;
			if (region.State == RegionState.Unlocked)
			{
				unlocked++;
			}
		}
		int signature = visible * 4096 + unlocked;
		if (signature == _regionSignature || visible == 0)
		{
			return;
		}
		_regionSignature = signature;
		int minX = int.MaxValue;
		int minZ = int.MaxValue;
		int maxX = int.MinValue;
		int maxZ = int.MinValue;
		foreach (var visibleRegion in regions)
		{
			if (visibleRegion == null || visibleRegion.State == RegionState.Hidden || visibleRegion.Area == null)
			{
				continue;
			}
			foreach (var cell in visibleRegion.Area)
			{
				if (cell.X < minX)
				{
					minX = cell.X;
				}
				if (cell.X > maxX)
				{
					maxX = cell.X;
				}
				if (cell.Z < minZ)
				{
					minZ = cell.Z;
				}
				if (cell.Z > maxZ)
				{
					maxZ = cell.Z;
				}
			}
		}
		if (minX > maxX)
		{
			return;
		}
		int wantW = maxX - minX + 1 + 2 * Margin;
		int wantH = maxZ - minZ + 1 + 2 * Margin;
		if ((wantW > MaxTexSide || wantH > MaxTexSide) && Time.unscaledTime >= _nextClampWarnAt)
		{
			// раньше усечение до MaxTexSide молчало: на мирах шире 2048 клеток карта
			// рисовалась смазанным краем (uv>1 при Clamp), а правки клеток за
			// пределами текстуры терялись — оператор должен видеть причину
			_nextClampWarnAt = Time.unscaledTime + 60f;
			MpLog.Info($"MAP schematic: bbox регионов {wantW}x{wantH} больше текстуры {MaxTexSide} — карта обрезана по краю");
		}
		BeginBuild(world, minX - Margin, minZ - Margin, Mathf.Min(wantW, MaxTexSide),
			Mathf.Min(wantH, MaxTexSide));
	}

	private static void BeginBuild(WorldManager world, int ox, int oz, int w, int h)
	{
		_wHeights = CreateHeightTable(_fHeights?.GetValue(world));
		_wVoxels = _fVoxels?.GetValue(world) as Dictionary<Xyz, Voxel>;
		_wBuildings = _fBuildings?.GetValue(world) as Dictionary<Xyz, object>;
		_gen = _fGenerator?.GetValue(world) as IWorldGenerator;
		_patches = null;
		try
		{
			var cover = LazyManager<CoverManager>.Current;
			_patches = cover != null ? CreatePatchTable(_fPatches?.GetValue(cover)) : null;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP schematic cover: {ex.Message}");
		}
		if (_wHeights == null || _wVoxels == null || _gen == null)
		{
			// сигнатура int.MinValue ниже заставляет CheckRegions звать BeginBuild каждые 5 с —
			// без backoff'а эта ошибка гремела бы вечно; логируем не чаще раза в 60 с
			// (как clamp-предупреждение выше), но и не в тишину после первой
			if (Time.unscaledTime >= _nextFieldsWarnAt)
			{
				_nextFieldsWarnAt = Time.unscaledTime + 60f;
				MpLog.Error("MAP schematic: приватные поля WorldManager не найдены (версия игры?) — остаётся рендер камерой");
			}
			_regionSignature = int.MinValue;
			return;
		}
		bool resize = Texture == null || Width != w || Height != h || OriginX != ox || OriginZ != oz;
		OriginX = ox;
		OriginZ = oz;
		Width = w;
		Height = h;
		if (resize)
		{
			if (Texture != null)
			{
				UnityEngine.Object.Destroy(Texture);
			}
			Texture = new Texture2D(w, h, TextureFormat.RGBA32, mipChain: true)
			{
				name = "VTMP_MapSchematic",
				wrapMode = TextureWrapMode.Clamp,
				filterMode = FilterMode.Trilinear,
				anisoLevel = 0
			};
			int n = w * h;
			_heights = new sbyte[n];
			_base = new Color32[n];
			_region = new byte[n];
			_kind = new byte[n];
			_pixels = new Color32[n];
			_scanTopY = new sbyte[n];
			for (int i = 0; i < n; i++)
			{
				_pixels[i] = Background;
			}
			// первая постройка: пока нет текстуры целиком — показывается рендер камерой
			Ready = false;
		}
		_buildRow = 0;
		_composeRow = 0;
		_building = true;
		// правки мира во время постройки ловятся хуками и доигрываются после
		_hooksLive = true;
		MpLog.Info($"MAP schematic: постройка {w}x{h} от ({ox},{oz}){(resize ? "" : " (регионы изменились)")}");
	}

	private static void StepBuild()
	{
		_sw.Restart();
		// проход 1: рельеф/цвет/регион по строкам
		while (_buildRow < Height && _sw.Elapsed.TotalMilliseconds < BuildBudgetMs)
		{
			int z = OriginZ + _buildRow;
			int row = _buildRow * Width;
			for (int i = 0; i < Width; i++)
			{
				ComputeBase(OriginX + i, z, row + i);
			}
			_buildRow++;
		}
		if (_buildRow < Height)
		{
			return;
		}
		// проход 2 (один раз): постройки — одним перебором сетки игры
		if (_composeRow == 0 && _buildRow == Height)
		{
			ScanAllBuildings();
			_buildRow = Height + 1;
		}
		while (_composeRow < Height && _sw.Elapsed.TotalMilliseconds < BuildBudgetMs)
		{
			int composeRowStart = _composeRow * Width;
			for (int i = 0; i < Width; i++)
			{
				Compose(i, _composeRow, composeRowStart + i);
			}
			_composeRow++;
			_pixelsDirty = true;
		}
		if (_composeRow >= Height)
		{
			_building = false;
			_nextApplyAt = 0f;
			// Ready — только после первой заливки в GPU, иначе кадр пустой текстуры
			_pendingReady = !Ready;
		}
	}

	private static int IndexOf(int x, int z)
	{
		int i = x - OriginX;
		int j = z - OriginZ;
		if (i < 0 || j < 0 || i >= Width || j >= Height)
		{
			return -1;
		}
		return j * Width + i;
	}

	private static void ProcessDirty()
	{
		if (_dirty.Count == 0)
		{
			return;
		}
		_dirtyBatch.Clear();
		foreach (long cellKey in _dirty)
		{
			_dirtyBatch.Add(cellKey);
			if (_dirtyBatch.Count >= DirtyPerFrame)
			{
				break;
			}
		}
		bool anyInside = false;
		foreach (long dirtyKey in _dirtyBatch)
		{
			_dirty.Remove(dirtyKey);
			int x = (int)(dirtyKey >> 32);
			int z = (int)(uint)dirtyKey;
			int idx = IndexOf(x, z);
			if (idx < 0)
			{
				continue;
			}
			anyInside = true;
			ComputeBase(x, z, idx);
			_kind[idx] = (byte)ScanColumn(x, z, _heights[idx]);
		}
		if (!anyInside)
		{
			// вся пачка за пределами текстуры (мир шире MaxTexSide): ни один буфер
			// не изменился — перекраска окрестности и заливка в GPU не нужны
			return;
		}
		// тени рельефа зависят от соседей — перекрашиваем окрестность
		foreach (long repaintKey in _dirtyBatch)
		{
			int cellI = (int)(repaintKey >> 32) - OriginX;
			int cellJ = (int)(uint)repaintKey - OriginZ;
			for (int dz = -1; dz <= 1; dz++)
			{
				for (int dx = -1; dx <= 1; dx++)
				{
					int i = cellI + dx;
					int j = cellJ + dz;
					if (i >= 0 && j >= 0 && i < Width && j < Height)
					{
						Compose(i, j, j * Width + i);
					}
				}
			}
		}
		_pixelsDirty = true;
	}

	/// <summary>Высота + цвет верхней грани + регион клетки — логикой QuickMesher/CoverManager.</summary>
	private static void ComputeBase(int x, int z, int idx)
	{
		var xz = new Xz(x, z);
		var regionManager = Manager<RegionManager>.Current;
		var region = regionManager?.GetRegion(xz);
		byte regionState = (byte)((region == null || region.State == RegionState.Hidden) ? 0 : (region.State == RegionState.Unlocked ? 2 : 1));
		_region[idx] = regionState;
		if (regionState == 0)
		{
			_heights[idx] = sbyte.MinValue;
			_base[idx] = Background;
			return;
		}
		if (!_wHeights.TryGet(xz, out var h))
		{
			h = Mathf.Clamp(_gen.GetOriginalHeight(xz), -32, 31);
		}
		_heights[idx] = (sbyte)h;
		var xyz = new Xyz(x, h, z);
		if (!_wVoxels.TryGetValue(xyz, out var voxel))
		{
			voxel = _gen.ComputeVoxel(xyz);
		}
		if (voxel.IsLiquid)
		{
			_base[idx] = Color32.Lerp(voxel.Color, WaterColor, 0.65f);
			return;
		}
		var color = voxel.Color;
		Color32 cover;
		byte alpha;
		if (TryGetPatch(xz, out var patchColor, out var patchY))
		{
			cover = patchColor;
			alpha = patchY == h ? patchColor.a : (byte)0;
		}
		else
		{
			cover = _gen.GetCoverColor(xz);
			alpha = (byte)Mathf.Min((1f - _gen.ComputeColdness(xyz)) * 255f, voxel.Color.a);
		}
		var c = alpha > 0 ? Color32.Lerp(color, cover, alpha / 255f) : color;
		c.a = 255;
		_base[idx] = c;
	}

	private static bool TryGetPatch(Xz xz, out Color32 color, out int y)
	{
		color = default;
		y = 0;
		return _patches != null && _patches.TryGet(xz, out color, out y);
	}

	/// <summary>Живой просмотр приватного словаря покрова игры Dictionary&lt;Xz, Patch&gt;:
	/// Patch — private struct игры, напрямую тип не назвать, поэтому словарь закрывается
	/// в generic-надстройку — TryGetValue и чтение полей идут без бокса ключа и значения
	/// (TryGetPatch зовётся на каждую клетку сборки и правок — миллионы раз). Словарь
	/// не копируется: рост травы и терраформ видны сразу, как в игре.</summary>
	private abstract class PatchTable
	{
		public abstract bool TryGet(Xz xz, out Color32 color, out int y);
	}

	private abstract class HeightTable
	{
		public abstract bool TryGet(Xz xz, out int height);
	}

	private sealed class HeightTable<T> : HeightTable
	{
		private readonly Dictionary<Xz, T> _heights;
		private readonly Func<T, int> _surface;

		public HeightTable(object heights, FieldInfo surfaceField)
		{
			_heights = (Dictionary<Xz, T>)heights;
			var p = Expression.Parameter(typeof(T), "h");
			Expression body = surfaceField == null ? p : Expression.Field(p, surfaceField);
			if (body.Type != typeof(int))
			{
				body = Expression.Convert(body, typeof(int));
			}
			_surface = Expression.Lambda<Func<T, int>>(body, p).Compile();
		}

		public override bool TryGet(Xz xz, out int height)
		{
			if (_heights.TryGetValue(xz, out var value))
			{
				height = _surface(value);
				return true;
			}
			height = 0;
			return false;
		}
	}

	private static HeightTable CreateHeightTable(object heights)
	{
		var t = heights?.GetType();
		if (t == null || !t.IsGenericType || t.GetGenericTypeDefinition() != typeof(Dictionary<,>)
			|| t.GetGenericArguments()[0] != typeof(Xz))
		{
			return null;
		}
		var valueType = t.GetGenericArguments()[1];
		FieldInfo surfaceField = null;
		if (valueType != typeof(int))
		{
			// WorldManager.ColumnHeights: Surface — высота верхней грани (как старый int),
			// Ground — отдельная высота грунта под водой/лавой.
			surfaceField = valueType.GetField("Surface", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (surfaceField == null)
			{
				return null;
			}
		}
		return (HeightTable)Activator.CreateInstance(typeof(HeightTable<>).MakeGenericType(valueType), heights, surfaceField);
	}

	private sealed class PatchTable<TPatch> : PatchTable where TPatch : struct
	{
		private readonly Dictionary<Xz, TPatch> _patches;
		private readonly Func<TPatch, Color32> _color;
		private readonly Func<TPatch, int> _y;

		public PatchTable(object patches, FieldInfo fColor, FieldInfo fY)
		{
			_patches = (Dictionary<Xz, TPatch>)patches;
			var p = Expression.Parameter(typeof(TPatch), "p");
			_color = Expression.Lambda<Func<TPatch, Color32>>(Expression.Field(p, fColor), p).Compile();
			_y = Expression.Lambda<Func<TPatch, int>>(Expression.Field(p, fY), p).Compile();
		}

		public override bool TryGet(Xz xz, out Color32 color, out int y)
		{
			if (!_patches.TryGetValue(xz, out var patch))
			{
				color = default;
				y = 0;
				return false;
			}
			color = _color(patch);
			y = _y(patch);
			return true;
		}
	}

	/// <summary>Снап живого словаря покрова из CoverManager: по типу значения собирает
	/// PatchTable&lt;T&gt;. Любое несоответствие (нет словаря, нет полей Color/Y, другой
	/// тип коллекции) — null: покров отключается до следующего мира, как и раньше.</summary>
	private static PatchTable CreatePatchTable(object patches)
	{
		var t = patches?.GetType();
		if (t != null && t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Dictionary<,>)
			&& t.GetGenericArguments()[0] == typeof(Xz))
		{
			var patchType = t.GetGenericArguments()[1];
			var fColor = patchType.GetField("Color", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			var fY = patchType.GetField("Y", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (fColor != null && fY != null)
			{
				return (PatchTable)Activator.CreateInstance(typeof(PatchTable<>).MakeGenericType(patchType), patches, fColor, fY);
			}
		}
		return null;
	}

	private static void ScanAllBuildings()
	{
		Array.Clear(_kind, 0, _kind.Length);
		if (_wBuildings == null)
		{
			return;
		}
		// буфер лидеров живёт в _scanTopY и аллоцируется только при resize; перед
		// сканом обязательно пересбрасывается: без сброса снесённая высокая
		// постройка побеждала бы новую низкую по остаточной высоте прошлого ребилда
		sbyte[] topY = _scanTopY;
		for (int i = 0; i < topY.Length; i++)
		{
			topY[i] = sbyte.MinValue;
		}
		foreach (var pair in _wBuildings)
		{
			int idx = IndexOf(pair.Key.X, pair.Key.Z);
			if (idx < 0 || pair.Value == null || pair.Key.Y < _heights[idx])
			{
				continue;
			}
			var kind = KindOfCell(pair.Value);
			if (kind == Kind.None)
			{
				continue;
			}
			int y = Mathf.Clamp(pair.Key.Y, -127, 127);
			if (y > topY[idx] || y == topY[idx] && (byte)kind > _kind[idx])
			{
				topY[idx] = (sbyte)y;
				_kind[idx] = (byte)kind;
			}
		}
	}

	/// <summary>Верхняя видимая постройка столбца (мосты над дорогами — мост). Туннели
	/// (ниже поверхности) не рисуются.</summary>
	private static Kind ScanColumn(int x, int z, int surface)
	{
		if (_wBuildings == null || surface == sbyte.MinValue)
		{
			return Kind.None;
		}
		for (int y = 63; y >= surface; y--)
		{
			if (_wBuildings.TryGetValue(new Xyz(x, y, z), out var found) && found != null)
			{
				var kind = KindOfCell(found);
				if (kind != Kind.None)
				{
					return kind;
				}
			}
		}
		return Kind.None;
	}

	private static Kind KindOfCell(object cell)
	{
		if (cell is Building building)
		{
			return KindOf(building);
		}
		var best = Kind.None;
		if (cell is List<Building> buildings)
		{
			for (int i = 0; i < buildings.Count; i++)
			{
				var kind = KindOf(buildings[i]);
				if ((byte)kind > (byte)best)
				{
					best = kind;
				}
			}
		}
		return best;
	}

	private static Kind KindOf(Building b)
	{
		switch (b)
		{
			case null:
				return Kind.None;
			case VehicleStation _:
				return Kind.Station;
			case VehicleDepot _:
				return Kind.Depot;
			case Rail _:
				return Kind.Rail;
			case Road _:
				return Kind.Road;
			case Conveyor _:
			case Pipe _:
				return Kind.Pipe;
			case Plant _:
				return Kind.Plant;
			case House _:
			case CityHall _:
			case Store _:
				return Kind.City;
			case Decoration _:
			case Pole _:
			case TrackTunnel _:
			case TrackBridge _:
				return Kind.None;
			default:
				return Kind.Company;
		}
	}

	/// <summary>Итоговый пиксель: база + отмывка рельефа (свет с северо-запада) + постройки
	/// плоскими цветами + затемнение закрытых регионов.</summary>
	private static void Compose(int i, int j, int idx)
	{
		byte regionState = _region[idx];
		if (regionState == 0)
		{
			_pixels[idx] = Background;
			return;
		}
		int h = _heights[idx];
		Color c = _base[idx];
		var kind = (Kind)_kind[idx];
		switch (kind)
		{
			case Kind.Road:
				c = RoadColor;
				break;
			case Kind.Rail:
				c = RailColor;
				break;
			case Kind.Pipe:
				c = PipeColor;
				break;
			case Kind.City:
				c = CityColor;
				break;
			case Kind.Company:
				c = CompanyColor;
				break;
			case Kind.Station:
				c = StationColor;
				break;
			case Kind.Depot:
				c = DepotColor;
				break;
			default:
				{
					if (kind == Kind.Plant)
					{
						c = Color.Lerp(c * 0.72f, PlantColor, 0.35f);
					}
					int hn = h;
					if (i > 0 && j + 1 < Height)
					{
						int n = _heights[idx + Width - 1];
						if (n != sbyte.MinValue)
						{
							hn = n;
						}
					}
					float shade = 1f + Mathf.Clamp(h - hn, -3, 3) * 0.08f;
					float tint = 0.9f + 0.1f * ((h + 32) / 63f);
					c *= shade * tint;
					break;
				}
		}
		if (regionState == 1)
		{
			float g = (c.r + c.g + c.b) / 3f;
			c = Color.Lerp(c, new Color(g, g, g), 0.55f) * 0.6f;
		}
		c.a = 1f;
		_pixels[idx] = c;
	}
}
