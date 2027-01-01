using System.Collections.Generic;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Отпечаток одного вида данных. По каждому участку (квадрат мира или машина) — сумма перемешанных
/// ключей и их число: порядок обхода не важен, поэтому у хоста и гостя отпечатки сравнимы.</summary>
internal sealed class LinkDigest
{
	internal readonly Dictionary<int, WorldZones.Acc> Parts = new();

	internal long Root { get; private set; }

	internal int Count { get; private set; }

	internal void Add(int part, ulong key)
	{
		Parts.TryGetValue(part, out var acc);
		acc.Sum = unchecked(acc.Sum + key);
		acc.Count++;
		Parts[part] = acc;
		Root = unchecked(Root + (long)key);
		Count++;
	}

	/// <summary>Участок, сумма которого уже посчитана.</summary>
	internal void AddPart(int part, WorldZones.Acc sum)
	{
		Parts[part] = sum;
		Root = unchecked(Root + (long)sum.Sum);
		Count += sum.Count;
	}

	internal bool Matches(NetMessage host)
	{
		return Root == host.ZoneRoot && Count == host.ChunkCount;
	}

	/// <summary>Участки, отличающиеся от хостовых. onlyCommon — не считать те, что есть у одной стороны:
	/// пропавшую машину вернёт сверка парка.</summary>
	internal List<int> DifferingFrom(NetMessage host, bool onlyCommon)
	{
		var differing = new List<int>();
		var seen = new HashSet<int>();
		for (int i = 0; i < host.ZoneKeys.Length; i++)
		{
			seen.Add(host.ZoneKeys[i]);
			bool standsHere = Parts.TryGetValue(host.ZoneKeys[i], out var mine);
			if (standsHere ? unchecked((long)mine.Sum) != host.ZoneSums[i] || mine.Count != host.ZoneCounts[i] : !onlyCommon)
			{
				differing.Add(host.ZoneKeys[i]);
			}
		}
		if (!onlyCommon)
		{
			foreach (int part in Parts.Keys)
			{
				if (!seen.Contains(part))
				{
					differing.Add(part);
				}
			}
		}
		differing.Sort();
		return differing;
	}

	/// <summary>Продолжить отпечаток ещё одним числом: порядок чисел важен.</summary>
	internal static ulong Chain(ulong hash, long value)
	{
		return WorldZones.Mix(unchecked((long)(hash * 31UL) + value));
	}
}
