using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Светофоры: на каком конце какого рельса стоит и какой. Горит он или нет, шлёт SignalSync.
/// Предмет — «рельс#конец=ассет светофора».</summary>
internal sealed class SignalLinks : LinkKind
{
	internal override string Name => "sig";

	internal override string Title => "светофоры";

	internal override bool Urgent => true;

	internal override bool Scan(LinkDigest digest)
	{
		ForEach((rail, end, signal) =>
		{
			ulong hash = LinkDigest.Chain(LinkRef.Hash(rail), BuildCapture.ShapeOf(rail));
			hash = LinkDigest.Chain(hash, end);
			digest.Add(WorldZones.ZoneKey(rail.Position.X, rail.Position.Z), LinkDigest.Chain(hash, signal.SharedData.AssetId));
		});
		return true;
	}

	internal override HashSet<string> ItemsIn(HashSet<int> parts)
	{
		var items = new HashSet<string>();
		ForEach((rail, end, signal) =>
		{
			if (parts.Contains(WorldZones.ZoneKey(rail.Position.X, rail.Position.Z)))
			{
				items.Add($"{LinkRef.Of(rail)}#{end}={signal.SharedData.AssetId}");
			}
		});
		return items;
	}

	// сначала снести лишние: на том же конце рельса может стоять светофор другого вида
	internal override void Repair(List<string> missing, List<string> extra)
	{
		foreach (string item in extra)
		{
			Apply(item, removed: true);
		}
		foreach (string item in missing)
		{
			Apply(item, removed: false);
		}
	}

	private static void Apply(string item, bool removed)
	{
		if (TryParse(item, out var end, out int signalAsset))
		{
			SignalSync.Apply(new NetMessage
			{
				Type = MsgType.SignalSyncMsg,
				SignalConnection = end,
				SignalAssetId = signalAsset,
				SignalRemoved = removed
			});
		}
	}

	internal static bool TryParse(string item, out TrackRefDto end, out int signalAsset)
	{
		end = null;
		if (!LinkRef.TrySplit(item, out string place, out signalAsset))
		{
			return false;
		}
		int at = place.IndexOf('#');
		var rail = at > 0 ? LinkRef.Parse(place.Substring(0, at)) : null;
		if (rail == null || !int.TryParse(place.Substring(at + 1), out int index))
		{
			return false;
		}
		end = new TrackRefDto
		{
			AssetId = rail.AssetId,
			X = rail.X,
			Y = rail.Y,
			Z = rail.Z,
			Rotation = rail.Rotation,
			Shape = rail.Shape,
			ConnectionIndex = index
		};
		return true;
	}

	private static void ForEach(Action<Rail, int, RailSignal> visit)
	{
		var rails = BuildingRegistry.Rails;
		for (int i = 0; i < rails.Count; i++)
		{
			var rail = rails[i];
			if (rail == null || !rail.IsBuilt)
			{
				continue;
			}
			for (int end = 0; end < rail.ConnectionCount; end++)
			{
				var signal = rail.GetConnection(end)?.Signal;
				if (signal != null && signal.IsBuilt && signal.SharedData != null)
				{
					visit(rail, end, signal);
				}
			}
		}
	}
}
