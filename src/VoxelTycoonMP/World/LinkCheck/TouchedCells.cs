using System;
using System.Collections.Generic;

namespace VoxelTycoonMP;

/// <summary>Клетки, где за игру меняли рельеф. Обходить всю карту ради сверки дорого, поэтому суммы участков
/// хранятся готовыми, а заново читаются только клетки, изменённые после прошлой сверки.</summary>
internal sealed class TouchedCells
{
	private sealed class Cell
	{
		// высота до первой правки
		public int Before;

		public int Height;
	}

	private readonly Dictionary<(int X, int Z), Cell> _cells = new();

	private readonly HashSet<(int X, int Z)> _dirty = new();

	private readonly Dictionary<int, WorldZones.Acc> _parts = new();

	internal int Count => _cells.Count;

	/// <summary>Клетку сейчас изменят. heightNow — высота до изменения.</summary>
	internal void Touch(int x, int z, Func<int, int, int> heightNow)
	{
		if (!_cells.ContainsKey((x, z)))
		{
			int height = heightNow(x, z);
			if (height == int.MinValue)
			{
				return;
			}
			_cells[(x, z)] = new Cell { Before = height, Height = height };
			AddToPart(x, z, height, 1);
		}
		_dirty.Add((x, z));
	}

	internal void Forget(int x, int z)
	{
		if (_cells.TryGetValue((x, z), out var cell))
		{
			AddToPart(x, z, cell.Height, -1);
			_cells.Remove((x, z));
			_dirty.Remove((x, z));
		}
	}

	internal void Refresh(Func<int, int, int> heightNow)
	{
		_dirty.RemoveWhere(cell => TryRefresh(cell.X, cell.Z, heightNow(cell.X, cell.Z)));
	}

	// false — высоту прочитать не удалось (int.MinValue): клетка ждёт следующей сверки
	private bool TryRefresh(int x, int z, int height)
	{
		if (height == int.MinValue)
		{
			return false;
		}
		var cell = _cells[(x, z)];
		if (height != cell.Height)
		{
			AddToPart(x, z, cell.Height, -1);
			cell.Height = height;
			AddToPart(x, z, height, 1);
		}
		return true;
	}

	internal void AddTo(LinkDigest digest)
	{
		foreach (var part in _parts)
		{
			digest.AddPart(part.Key, part.Value);
		}
	}

	internal HashSet<string> ItemsIn(HashSet<int> parts)
	{
		var items = new HashSet<string>();
		foreach (var pair in _cells)
		{
			if (parts.Contains(WorldZones.ZoneKey(pair.Key.X, pair.Key.Z)))
			{
				items.Add(Item(pair.Key.X, pair.Key.Z, pair.Value.Height));
			}
		}
		return items;
	}

	/// <summary>Гость сравнивает не списки, а высоты: вошедший позже не видел ранних правок, но получил их вместе
	/// с миром. Такие клетки он запоминает, а свои нетронутые, которых у хоста нет, забывает. Клетка, чью высоту
	/// прочитать не удалось, ждёт следующей сверки.</summary>
	internal void Compare(HashSet<string> host, HashSet<string> local, List<string> missing, List<string> extra, Func<int, int, int> heightNow)
	{
		var hostCells = new HashSet<(int X, int Z)>();
		foreach (string item in host)
		{
			if (!TryParse(item, out int x, out int z, out int height))
			{
				continue;
			}
			hostCells.Add((x, z));
			int current = heightNow(x, z);
			if (current == height)
			{
				Touch(x, z, heightNow);
			}
			else if (current != int.MinValue)
			{
				missing.Add(item);
			}
		}
		foreach (string item in local)
		{
			if (!TryParse(item, out int x, out int z, out _) || hostCells.Contains((x, z)))
			{
				continue;
			}
			int current = heightNow(x, z);
			if (BeforeOf(x, z) == current)
			{
				Forget(x, z);
			}
			else if (current != int.MinValue)
			{
				extra.Add(item);
			}
		}
	}

	internal int BeforeOf(int x, int z)
	{
		return _cells.TryGetValue((x, z), out var cell) ? cell.Before : int.MinValue;
	}

	internal static string Item(int x, int z, int height)
	{
		return $"{x},{z}={height}";
	}

	internal static bool TryParse(string item, out int x, out int z, out int height)
	{
		x = z = height = 0;
		string[] fields = item?.Split(',', '=');
		return fields?.Length == 3 && int.TryParse(fields[0], out x) && int.TryParse(fields[1], out z) && int.TryParse(fields[2], out height);
	}

	private void AddToPart(int x, int z, int height, int sign)
	{
		ulong key = LinkDigest.Chain(LinkDigest.Chain(LinkDigest.Chain(17, x), z), height);
		int part = WorldZones.ZoneKey(x, z);
		_parts.TryGetValue(part, out var acc);
		acc.Sum = sign > 0 ? unchecked(acc.Sum + key) : unchecked(acc.Sum - key);
		acc.Count += sign;
		if (acc.Count == 0)
		{
			_parts.Remove(part);
		}
		else
		{
			_parts[part] = acc;
		}
	}
}
