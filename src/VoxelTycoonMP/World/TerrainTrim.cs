using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Generators;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Сейв для передачи без того, что клиент достроит сам из seed. Кэш высот, вокселей и
/// заплаток покрытия в сейве игры — это результаты генератора плюс правки игроков; записи,
/// совпадающие с генератором, не пишутся (формат файла тот же: счётчик + записи, игра на
/// клиенте создаёт недостающее лениво, как при любой новой игре). Работает только между
/// Begin() и Dispose() вокруг сейва для входа клиента; обычные сейвы игрока не затрагиваются.
/// Бюджет по времени: сверх него записи пишутся как есть, зависание хоста ограничено.</summary>
internal static class TerrainTrim
{
	public const float BudgetSeconds = 8f;

	private sealed class Scope : IDisposable
	{
		public void Dispose()
		{
			Active = false;
			LogReport();
			BuildProbe();
		}
	}

	public static bool Active { get; private set; }

	// забывается вместе с сетевой игрой: один TerrainTrimFailed не должен выключать урезание до перезапуска
	private sealed class State
	{
		/// <summary>Клиент сообщил о расхождении рельефа: до конца сессии отдаём полный сейв.</summary>
		internal bool DisabledForSession;

		/// <summary>Последний итог урезания (хост) и сверки (клиент) — для отчёта здоровья.</summary>
		internal string LastTrimSummary;

		internal string LastVerifySummary;
	}

	private static readonly SessionData<State> Session = new();

	public static bool DisabledForSession
	{
		get => Session.Current.DisabledForSession;
		private set => Session.Current.DisabledForSession = value;
	}

	public static string LastTrimSummary
	{
		get => Session.Current.LastTrimSummary;
		private set => Session.Current.LastTrimSummary = value;
	}

	public static string LastVerifySummary
	{
		get => Session.Current.LastVerifySummary;
		private set => Session.Current.LastVerifySummary = value;
	}

	/// <summary>Хост: рапорт клиента о расхождении рельефа подтверждён — до конца сессии
	/// отдаём полный сейв (забывается только с концом сетевой игры).</summary>
	internal static void DisableForSession()
	{
		DisabledForSession = true;
	}

	private static int[] _lastProbe;

	private static readonly Stopwatch _watch = new();

	private static int _heightsTotal;

	private static int _heightsKept;

	private static int _voxelsTotal;

	private static int _voxelsKept;

	private static int _patchesTotal;

	private static int _patchesKept;

	private static bool _budgetExceeded;

	private static bool _reflectionReady;

	private static bool _reflectionFailed;

	private static AccessTools.FieldRef<WorldManager, Dictionary<Xz, int>> _heightsRef;

	private static AccessTools.FieldRef<WorldManager, Dictionary<Xyz, Voxel>> _voxelsRef;

	private static AccessTools.FieldRef<WorldManager, Dictionary<Xz, Chunk>> _chunksRef;

	private static AccessTools.FieldRef<WorldManager, IWorldGenerator> _generatorRef;

	private static FieldInfo _patchesField;

	private static FieldInfo _dirtyField;

	private static FieldInfo _staticField;

	private static FieldInfo _patchColor;

	private static FieldInfo _patchGrow;

	private static FieldInfo _patchMax;

	private static FieldInfo _patchY;

	/// <summary>Включает урезанную запись на время одного сейва. null — отключено настройкой.</summary>
	public static IDisposable Begin()
	{
		if (!Ui.MpSettings.Data.TrimTerrainOnTransfer || DisabledForSession)
		{
			return null;
		}
		_heightsTotal = _heightsKept = _voxelsTotal = _voxelsKept = _patchesTotal = _patchesKept = 0;
		_budgetExceeded = false;
		_watch.Restart();
		Active = true;
		return new Scope();
	}

	private static void LogReport()
	{
		_watch.Stop();
		long total = _heightsTotal + _voxelsTotal + _patchesTotal;
		if (total == 0)
		{
			LastTrimSummary = $"ничего не отброшено ({_watch.ElapsedMilliseconds} мс)";
			MpLog.Info($"TERRAIN-TRIM: {LastTrimSummary}");
			return;
		}
		LastTrimSummary = $"высоты {_heightsTotal}->{_heightsKept}, воксели {_voxelsTotal}->{_voxelsKept}, "
			+ $"покрытие {_patchesTotal}->{_patchesKept}, {_watch.ElapsedMilliseconds} мс"
			+ (_budgetExceeded ? " (БЮДЖЕТ ПРЕВЫШЕН: хвост записан без фильтра)" : "");
		MpLog.Info($"TERRAIN-TRIM: {LastTrimSummary}");
	}

	private static int PackColor(Color32 color)
	{
		return color.r | (color.g << 8) | (color.b << 16) | (color.a << 24);
	}

	/// <summary>Контрольные клетки для клиента: ~160 равномерно по кэшу высот и до 40 с правками
	/// игроков. После загрузки клиент сверит свой рельеф с этими числами.</summary>
	private static void BuildProbe()
	{
		_lastProbe = null;
		if (!EnsureReflection())
		{
			return;
		}
		try
		{
			var world = Manager<WorldManager>.Current;
			var heights = _heightsRef(world);
			var voxels = _voxelsRef(world);
			var generator = _generatorRef(world);
			var cells = new List<KeyValuePair<Xz, int>>();
			int stride = Math.Max(1, heights.Count / 160);
			int index = 0;
			int edited = 0;
			int scanned = 0;
			foreach (var height in heights)
			{
				if (index++ % stride == 0 && cells.Count < 160)
				{
					cells.Add(height);
				}
				if (edited < 40 && scanned++ < 20000 && OriginalHeight(generator, height.Key) != height.Value)
				{
					cells.Add(height);
					edited++;
				}
			}
			var probe = new List<int>(cells.Count * 4);
			foreach (var cell in cells)
			{
				var surface = new Xyz(cell.Key.X, cell.Value, cell.Key.Z);
				Voxel voxel = voxels.TryGetValue(surface, out var cached) ? cached : generator.ComputeVoxel(surface);
				probe.Add(cell.Key.X);
				probe.Add(cell.Key.Z);
				probe.Add(cell.Value);
				probe.Add(PackColor(voxel.Color));
			}
			_lastProbe = probe.ToArray();
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TerrainTrim.BuildProbe", swallowed);
			_lastProbe = null;
		}
	}

	/// <summary>JSON сообщения TerrainProbe для только что сохранённого мира; null — нечего слать.</summary>
	public static string TakeProbeJson()
	{
		var probe = _lastProbe;
		_lastProbe = null;
		if (probe == null || probe.Length == 0)
		{
			return null;
		}
		return MpJson.Serialize(new NetMessage
		{
			Type = MsgType.TerrainProbe,
			TerrainProbe = probe
		});
	}

	/// <summary>Клиент: сверка своего рельефа с контрольными клетками хоста.</summary>
	public static bool Verify(int[] probe, out int checkedCells, out int mismatches)
	{
		checkedCells = 0;
		mismatches = 0;
		bool matches = true;
		if (probe != null && probe.Length >= 4)
		{
			var world = Manager<WorldManager>.Current;
			for (int i = 0; i + 3 < probe.Length; i += 4)
			{
				var column = new Xz(probe[i], probe[i + 1]);
				int height = world.GetHeight(column);
				int color = PackColor(world.GetVoxel(new Xyz(column.X, probe[i + 2], column.Z)).Color);
				checkedCells++;
				if (height != probe[i + 2] || color != probe[i + 3])
				{
					mismatches++;
				}
			}
			matches = ProbeAcceptable(mismatches, checkedCells);
		}
		LastVerifySummary = $"{(matches ? "совпал" : "НЕ СОВПАЛ")}: {mismatches} из {checkedCells} контрольных клеток отличаются";
		return matches;
	}

	/// <summary>Правки хоста между сейвом и проверкой законно меняют единичные клетки: до 10%
	/// (не меньше трёх) расхождений не считаются поломкой.</summary>
	public static bool ProbeAcceptable(int mismatches, int checkedCells)
	{
		return mismatches <= Math.Max(3, checkedCells / 10);
	}

	private static bool OverBudget()
	{
		if (_budgetExceeded)
		{
			return true;
		}
		if (_watch.Elapsed.TotalSeconds > BudgetSeconds)
		{
			_budgetExceeded = true;
		}
		return _budgetExceeded;
	}

	private static bool EnsureReflection()
	{
		if (_reflectionReady)
		{
			return true;
		}
		if (_reflectionFailed)
		{
			return false;
		}
		try
		{
			_heightsRef = AccessTools.FieldRefAccess<WorldManager, Dictionary<Xz, int>>("_heights");
			_voxelsRef = AccessTools.FieldRefAccess<WorldManager, Dictionary<Xyz, Voxel>>("_voxels");
			_chunksRef = AccessTools.FieldRefAccess<WorldManager, Dictionary<Xz, Chunk>>("_chunks");
			_generatorRef = AccessTools.FieldRefAccess<WorldManager, IWorldGenerator>("_generator");
			var flags = BindingFlags.Instance | BindingFlags.NonPublic;
			_patchesField = typeof(CoverManager).GetField("_patches", flags);
			_dirtyField = typeof(CoverManager).GetField("_dirty", flags);
			_staticField = typeof(CoverManager).GetField("_static", flags);
			var patchType = typeof(CoverManager).GetNestedType("Patch", BindingFlags.NonPublic);
			_patchColor = patchType?.GetField("Color");
			_patchGrow = patchType?.GetField("LastGrowTime");
			_patchMax = patchType?.GetField("MaxAlpha");
			_patchY = patchType?.GetField("Y");
			_reflectionReady = _patchesField != null && _dirtyField != null && _staticField != null
				&& _patchColor != null && _patchGrow != null && _patchMax != null && _patchY != null;
			if (!_reflectionReady)
			{
				_reflectionFailed = true;
				MpLog.Error("TERRAIN-TRIM: поля игры не найдены, урезание отключено");
			}
		}
		catch (Exception swallowed)
		{
			_reflectionFailed = true;
			MpLog.Swallowed("TerrainTrim.EnsureReflection", swallowed);
		}
		return _reflectionReady;
	}

	private static int OriginalHeight(IWorldGenerator generator, Xz xz)
	{
		return Mathf.Clamp(generator.GetOriginalHeight(xz), -32, 31);
	}

	private static bool VoxelEquals(Voxel a, Voxel b)
	{
		return a.Transparency == b.Transparency
			&& a.IsLiquid == b.IsLiquid
			&& a.Color.r == b.Color.r
			&& a.Color.g == b.Color.g
			&& a.Color.b == b.Color.b
			&& a.Color.a == b.Color.a;
	}

	/// <summary>Вместо WorldManager.Write. true — запись выполнена здесь.</summary>
	public static bool TryWriteWorld(WorldManager world, StateBinaryWriter writer)
	{
		if (!Active || !EnsureReflection())
		{
			return false;
		}
		try
		{
			var heights = _heightsRef(world);
			var voxels = _voxelsRef(world);
			var chunks = _chunksRef(world);
			var generator = _generatorRef(world);
			var keptHeights = new List<KeyValuePair<Xz, int>>();
			foreach (var height in heights)
			{
				if (OverBudget() || OriginalHeight(generator, height.Key) != height.Value)
				{
					keptHeights.Add(height);
				}
			}
			var keptVoxels = new List<KeyValuePair<Xyz, Voxel>>();
			foreach (var voxel in voxels)
			{
				bool keep = true;
				if (!OverBudget())
				{
					var column = new Xz(voxel.Key.X, voxel.Key.Z);
					int effective = heights.TryGetValue(column, out int stored) ? stored : OriginalHeight(generator, column);
					Voxel expected = voxel.Key.Y > effective ? default : generator.ComputeVoxel(voxel.Key);
					keep = !VoxelEquals(voxel.Value, expected);
				}
				if (keep)
				{
					keptVoxels.Add(voxel);
				}
			}
			// запись — в буфер, а не в сам writer: исключение посреди записи оставляло
			// в одноразовом writer'е копии сейва частичные данные, возврат false запускал
			// оригинальный Write в тот же поток — задвоение и нечитаемый сейв для входа
			// клиента. В реальный writer блок попадает целиком, только после успеха
			using (var bufferStream = new MemoryStream())
			using (var buffer = new StateBinaryWriter(bufferStream, true))
			{
				buffer.WriteInt(keptHeights.Count);
				foreach (var height in keptHeights)
				{
					buffer.WriteXz(height.Key);
					buffer.WriteInt(height.Value);
				}
				buffer.WriteInt(keptVoxels.Count);
				foreach (var voxel in keptVoxels)
				{
					buffer.WriteXyz(voxel.Key);
					buffer.WriteVoxel(voxel.Value);
				}
				buffer.WriteInt(chunks.Count);
				foreach (var chunk in chunks)
				{
					buffer.WriteXz(chunk.Key);
					chunk.Value.Write(buffer);
				}
				writer.WriteBytes(bufferStream.ToArray());
			}
			// счётчики — только после успешной записи: при сбое метод вернёт false, сейв
			// целиком напишет оригинальный Write без урезания, и отчёт здоровья не должен
			// обещать урезание, которого в файле нет
			_heightsTotal = heights.Count;
			_heightsKept = keptHeights.Count;
			_voxelsTotal = voxels.Count;
			_voxelsKept = keptVoxels.Count;
			return true;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TerrainTrim.TryWriteWorld", swallowed);
			return false;
		}
	}

	private struct PatchRow
	{
		public Xz Key;

		public Color32 Color;

		public int Y;

		public float Grow;

		public byte Max;
	}

	/// <summary>Вместо CoverManager.Write. true — запись выполнена здесь.</summary>
	public static bool TryWriteCover(CoverManager cover, StateBinaryWriter writer)
	{
		if (!Active || !EnsureReflection())
		{
			return false;
		}
		try
		{
			var world = Manager<WorldManager>.Current;
			var heights = _heightsRef(world);
			var voxels = _voxelsRef(world);
			var generator = _generatorRef(world);
			var patches = _patchesField.GetValue(cover) as IDictionary;
			var dirty = (UniqueList<Xz>)_dirtyField.GetValue(cover);
			var statics = (HashSet<Xz>)_staticField.GetValue(cover);
			if (patches == null)
			{
				return false;
			}
			Xz[] dirtyArray = dirty.ToArray();
			// заплатки растущих клеток и их соседей нужны игре как есть: рост читает
			// _patches[сосед] напрямую, без TryGetValue
			var protect = new HashSet<Xz>(dirtyArray);
			foreach (Xz cell in dirtyArray)
			{
				protect.Add(new Xz(cell.X + 1, cell.Z));
				protect.Add(new Xz(cell.X - 1, cell.Z));
				protect.Add(new Xz(cell.X, cell.Z + 1));
				protect.Add(new Xz(cell.X, cell.Z - 1));
			}
			var kept = new List<PatchRow>();
			int total = 0;
			foreach (DictionaryEntry entry in patches)
			{
				total++;
				var row = new PatchRow
				{
					Key = (Xz)entry.Key,
					Color = (Color32)_patchColor.GetValue(entry.Value),
					Grow = (float)_patchGrow.GetValue(entry.Value),
					Max = (byte)_patchMax.GetValue(entry.Value),
					Y = (int)_patchY.GetValue(entry.Value)
				};
				bool keep = true;
				if (!OverBudget() && !protect.Contains(row.Key) && !statics.Contains(row.Key))
				{
					int effective = heights.TryGetValue(row.Key, out int stored) ? stored : OriginalHeight(generator, row.Key);
					if (row.Y == effective)
					{
						var xyz = new Xyz(row.Key.X, row.Y, row.Key.Z);
						Voxel voxel = voxels.TryGetValue(xyz, out var cached) ? cached : generator.ComputeVoxel(xyz);
						// то же, что CoverManager.InitializePatch(xyz, 1f, null)
						byte max = (byte)Mathf.Min((1f - generator.ComputeColdness(xyz)) * 255f, (int)voxel.Color.a);
						Color32 original = generator.GetCoverColor(row.Key);
						keep = !(row.Max == max
							&& row.Color.a == max
							&& row.Color.r == original.r
							&& row.Color.g == original.g
							&& row.Color.b == original.b);
					}
				}
				if (keep)
				{
					kept.Add(row);
				}
			}
			// та же буферизация, что в TryWriteWorld: сбой записи не должен оставлять
			// частичные данные в writer'е перед запуском оригинального CoverManager.Write
			using (var bufferStream = new MemoryStream())
			using (var buffer = new StateBinaryWriter(bufferStream, true))
			{
				buffer.WriteInt(kept.Count);
				foreach (var row in kept)
				{
					buffer.WriteXz(row.Key);
					buffer.WriteColor(row.Color, writeAlpha: true);
					buffer.WriteInt(row.Y);
					buffer.WriteFloat(row.Grow);
					buffer.WriteByte(row.Max);
				}
				buffer.WriteXzArray(dirtyArray);
				buffer.WriteXzArray(new List<Xz>(statics).ToArray());
				writer.WriteBytes(bufferStream.ToArray());
			}
			// счётчики — после успешной записи, по той же причине, что и в TryWriteWorld
			_patchesTotal = total;
			_patchesKept = kept.Count;
			return true;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("TerrainTrim.TryWriteCover", swallowed);
			return false;
		}
	}
}
