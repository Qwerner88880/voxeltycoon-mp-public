using System.Collections.Generic;
using System.Linq;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Гость: ответ хоста об участках собирается из частей. Части другого ответа сюда не попадают:
/// смесь двух снимков показала бы лишним то, что у хоста стоит, и наоборот.</summary>
internal sealed class ZoneAnswer
{
	private readonly HashSet<string> _keys = new();

	private NetMessage _first;

	private int _expectedChunk;

	/// <summary>Весь список, когда пришла последняя часть; иначе null.</summary>
	public HashSet<string> Add(NetMessage part)
	{
		if (part.ChunkIndex == 0)
		{
			_keys.Clear();
			_first = part;
			_expectedChunk = 0;
		}
		if (_first == null || part.ChunkIndex != _expectedChunk || !SameAnswer(_first, part))
		{
			return null;
		}
		_keys.UnionWith(part.BuildingRefs);
		_expectedChunk++;
		if (_expectedChunk < part.ChunkCount)
		{
			return null;
		}
		_first = null;
		return new HashSet<string>(_keys);
	}

	private static bool SameAnswer(NetMessage first, NetMessage part)
	{
		return first.WorldSeq == part.WorldSeq && first.ChunkCount == part.ChunkCount && first.ZoneKeys.SequenceEqual(part.ZoneKeys);
	}
}
