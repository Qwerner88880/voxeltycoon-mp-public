using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Ссылки партии, которые осталось разрешить, сгруппированные по активу, клетке и высоте
// (всё, кроме поворота, что сверяет совпадение); группа ищется двоичным поиском. Мир
// обходится один раз, и на каждую постройку проверяются только ссылки её клетки.
// Словарь здесь не годится: хеш ключа из четырёх чисел, которые гость задаёт из сети,
// детерминирован — партия с одним хешем строила группы за квадратичное время. Сортировка
// даёт N·log N на любом входе
internal sealed class BuildRefGroups
{
	private readonly BuildRefKey[] _keys;

	private readonly int[][] _indexes;

	private BuildRefGroups(BuildRefSlot[] slots, int count)
	{
		Count = count;
		if (count == 0)
		{
			_keys = new BuildRefKey[0];
			_indexes = new int[0][];
			return;
		}
		Array.Sort(slots, 0, count);
		var keys = new List<BuildRefKey>();
		var indexes = new List<int[]>();
		for (int start = 0; start < count; )
		{
			int end = start + 1;
			while (end < count && slots[end].Key.CompareTo(slots[start].Key) == 0)
			{
				end++;
			}
			var run = new int[end - start];
			for (int i = 0; i < run.Length; i++)
			{
				run[i] = slots[start + i].Index;
			}
			keys.Add(slots[start].Key);
			indexes.Add(run);
			start = end;
		}
		_keys = keys.ToArray();
		_indexes = indexes.ToArray();
	}

	/// <summary>Число ссылок партии в группах</summary>
	public int Count { get; }

	/// <summary>Группирует непустые ссылки партии</summary>
	public static BuildRefGroups Of(List<BuildingRefDto> requestedRefs)
	{
		var slots = new BuildRefSlot[requestedRefs.Count];
		int count = 0;
		for (int j = 0; j < requestedRefs.Count; j++)
		{
			var wanted = requestedRefs[j];
			if (wanted != null)
			{
				slots[count++] = new BuildRefSlot(BuildRefKey.Of(wanted), j);
			}
		}
		return new BuildRefGroups(slots, count);
	}

	/// <summary>Номера ссылок в партии, стоящих в клетке постройки; null — таких ссылок нет</summary>
	public int[] IndexesOf(Building building)
	{
		return IndexesOf(BuildRefKey.Of(building));
	}

	private int[] IndexesOf(BuildRefKey key)
	{
		int low = 0;
		int high = _keys.Length - 1;
		while (low <= high)
		{
			int middle = low + ((high - low) >> 1);
			int order = key.CompareTo(_keys[middle]);
			if (order == 0)
			{
				return _indexes[middle];
			}
			if (order < 0)
			{
				high = middle - 1;
			}
			else
			{
				low = middle + 1;
			}
		}
		return null;
	}
}

// Слот сортировки: ключ и номер ссылки в партии; при равных ключах — по номеру, чтобы
// группа всегда была в порядке партии
internal readonly struct BuildRefSlot : IComparable<BuildRefSlot>
{
	public readonly BuildRefKey Key;

	public readonly int Index;

	public BuildRefSlot(BuildRefKey key, int index)
	{
		Key = key;
		Index = index;
	}

	public int CompareTo(BuildRefSlot other)
	{
		int order = Key.CompareTo(other.Key);
		return order != 0 ? order : Index.CompareTo(other.Index);
	}
}

// Актив, клетка и высота — всё, кроме поворота, что сверяет совпадение ссылки с постройкой
internal readonly struct BuildRefKey : IComparable<BuildRefKey>, IEquatable<BuildRefKey>
{
	private readonly int _assetId;

	private readonly int _x;

	private readonly int _y;

	private readonly int _z;

	private BuildRefKey(int assetId, int x, int y, int z)
	{
		_assetId = assetId;
		_x = x;
		_y = y;
		_z = z;
	}

	public static BuildRefKey Of(BuildingRefDto reference)
	{
		return new BuildRefKey(reference.AssetId, reference.X, reference.Y, reference.Z);
	}

	public static BuildRefKey Of(Building building)
	{
		var position = building.Position;
		return new BuildRefKey(building.AssetId, position.X, position.Y, position.Z);
	}

	public bool Equals(BuildRefKey other)
	{
		return CompareTo(other) == 0;
	}

	public override bool Equals(object obj)
	{
		return obj is BuildRefKey other && Equals(other);
	}

	public override int GetHashCode()
	{
		return unchecked((((_assetId * 397) ^ _x) * 73856093) ^ (_y * 19349663) ^ (_z * 83492791));
	}

	// Порядок групп: актив, затем клетка и высота
	public int CompareTo(BuildRefKey other)
	{
		int order = _assetId.CompareTo(other._assetId);
		if (order != 0)
		{
			return order;
		}
		order = _x.CompareTo(other._x);
		if (order != 0)
		{
			return order;
		}
		order = _y.CompareTo(other._y);
		return order != 0 ? order : _z.CompareTo(other._z);
	}
}
