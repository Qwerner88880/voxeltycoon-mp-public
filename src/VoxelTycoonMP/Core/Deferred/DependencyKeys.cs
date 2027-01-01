using System;
using System.Collections.Generic;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Исход проверки ключа зависимости хостом (NetMessage.DependencyStatuses).</summary>
public enum DependencyKeyStatus : byte
{
	/// <summary>есть в живом индексе — клиент ждёт готовности.</summary>
	Exists = 0,

	/// <summary>в индексе нет и недавно не удалялся — считать недостающим.</summary>
	Missing = 1,

	/// <summary>недавно удалён хостом (с worldSeq) — терминальный отказ.</summary>
	RemovedByHost = 2,

	/// <summary>ключ не разбирается — терминальный отказ.</summary>
	InvalidKey = 3
}

// Ключ зависимости «ассет + клетка» без поворота и пересборка refs в записи реестра.
internal static class DependencyKeys
{
	internal static string Of(int assetId, int x, int y, int z)
	{
		return $"{assetId}|{x},{y},{z}";
	}

	internal static bool AllRefsLive(BuildingRefDto[] refs, HashSet<string> liveIndex)
	{
		foreach (var buildingRef in refs)
		{
			if (buildingRef != null
				&& !liveIndex.Contains(Of(buildingRef.AssetId, buildingRef.X, buildingRef.Y, buildingRef.Z)))
			{
				return false;
			}
		}
		return true;
	}

	internal static bool TryParse(string key, out BuildingRefDto reference)
	{
		reference = null;
		if (string.IsNullOrEmpty(key))
		{
			return false;
		}
		int separator = key.IndexOf('|');
		if (separator <= 0)
		{
			return false;
		}
		if (!int.TryParse(key.Substring(0, separator), out var assetId))
		{
			return false;
		}
		string[] coords = key.Substring(separator + 1).Split(',');
		if (coords.Length != 3
			|| !int.TryParse(coords[0], out var x)
			|| !int.TryParse(coords[1], out var y)
			|| !int.TryParse(coords[2], out var z))
		{
			return false;
		}
		reference = new BuildingRefDto
		{
			AssetId = assetId,
			X = x,
			Y = y,
			Z = z,
			Rotation = 0
		};
		return true;
	}

	internal static DependencyRegistry.DependencyRef[] ToRefs(BuildingRefDto[] refs,
		DependencyRegistry.DepKind[] kinds, int[] connections)
	{
		var deps = new DependencyRegistry.DependencyRef[refs.Length];
		for (int i = 0; i < refs.Length; i++)
		{
			deps[i] = new DependencyRegistry.DependencyRef
			{
				Ref = refs[i],
				Kind = (kinds != null && i < kinds.Length) ? kinds[i] : DependencyRegistry.DepKind.Building,
				ConnectionIndex = (connections != null && i < connections.Length) ? connections[i] : 0
			};
		}
		return deps;
	}
}
