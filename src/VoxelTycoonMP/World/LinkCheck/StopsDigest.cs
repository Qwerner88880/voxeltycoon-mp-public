using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Отпечаток списка остановок. detailed — вместе с выбором платформ и вагонов.</summary>
internal static class StopsDigest
{
	/// <summary>Остановку на снесённой станции гость вправе не знать, поэтому в отпечаток она не идёт.</summary>
	internal static ulong Of(ulong hash, int traverseOrder, List<RouteTaskDto> stops, bool detailed)
	{
		if (detailed)
		{
			hash = LinkDigest.Chain(hash, traverseOrder);
		}
		foreach (var stop in stops)
		{
			if (stop?.Building == null || LostStops.Is(stop))
			{
				continue;
			}
			hash = LinkRef.Hash(LinkDigest.Chain(hash, stop.Kind), stop.Building);
			hash = LinkDigest.Chain(hash, stop.Behavior);
			if (detailed)
			{
				hash = Of(hash, stop.PlatformIndexes);
			}
			foreach (var step in stop.SubTasks ?? Array.Empty<RouteSubTaskDto>())
			{
				hash = Of(hash, step, detailed);
			}
		}
		return hash;
	}

	private static ulong Of(ulong hash, RouteSubTaskDto step, bool detailed)
	{
		hash = LinkDigest.Chain(hash, step.Kind);
		hash = LinkDigest.Chain(hash, step.LoadMode);
		hash = LinkDigest.Chain(hash, step.UnloadMode);
		hash = LinkDigest.Chain(hash, Mathf.RoundToInt(step.WaitDelay * 100f));
		hash = LinkDigest.Chain(hash, step.RefitItemId);
		return detailed ? Of(hash, step.UnitIndexes) : hash;
	}

	// null — «все»: это не то же самое, что пустой выбор
	private static ulong Of(ulong hash, int[] chosen)
	{
		if (chosen == null)
		{
			return LinkDigest.Chain(hash, -1);
		}
		var sorted = (int[])chosen.Clone();
		Array.Sort(sorted);
		hash = LinkDigest.Chain(hash, sorted.Length);
		foreach (int index in sorted)
		{
			hash = LinkDigest.Chain(hash, index);
		}
		return hash;
	}
}
