using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Electricity;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Провода между опорами. Предмет — «опора|опора»: какая из двух первая, решает отпечаток места, а
/// не порядок, в котором их соединяли.</summary>
internal sealed class WireLinks : LinkKind
{
	internal override string Name => "wire";

	internal override string Title => "провода";

	internal override bool Scan(LinkDigest digest)
	{
		ForEach((first, second, part, hash) => digest.Add(part, hash));
		return true;
	}

	internal override HashSet<string> ItemsIn(HashSet<int> parts)
	{
		var items = new HashSet<string>();
		ForEach((first, second, part, hash) =>
		{
			if (parts.Contains(part))
			{
				items.Add($"{LinkRef.Of(first)}|{LinkRef.Of(second)}");
			}
		});
		return items;
	}

	internal override void Repair(List<string> missing, List<string> extra)
	{
		foreach (string item in extra)
		{
			if (TryParse(item, out var from, out var to))
			{
				WireSync.RemoveLocal(from, to);
			}
		}
		foreach (string item in missing)
		{
			if (TryParse(item, out var from, out var to))
			{
				WireSync.Apply(new NetMessage
				{
					Type = MsgType.WireSyncMsg,
					WireA = new BuildingRefDto[] { from },
					WireB = new BuildingRefDto[] { to }
				});
			}
		}
	}

	internal static bool TryParse(string item, out BuildingRefDto from, out BuildingRefDto to)
	{
		int at = item.IndexOf('|');
		from = at > 0 ? LinkRef.Parse(item.Substring(0, at)) : null;
		to = at > 0 ? LinkRef.Parse(item.Substring(at + 1)) : null;
		return from != null && to != null;
	}

	private static void ForEach(Action<Pole, Pole, int, ulong> visit)
	{
		var others = new HashSet<Pole>();
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < buildings.Count; i++)
		{
			if (buildings[i] is not Pole pole || !pole.IsBuilt || pole._wires.Count == 0)
			{
				continue;
			}
			ulong mine = LinkRef.Hash(pole);
			int part = WorldZones.ZoneKey(pole.Position.X, pole.Position.Z);
			// один провод игра помнит у обеих опор, а повторно натянутый — дважды у каждой
			others.Clear();
			foreach (var wire in pole._wires)
			{
				var other = wire.GetOtherPole(pole);
				if (other == null || other == pole || !others.Add(other))
				{
					continue;
				}
				ulong theirs = LinkRef.Hash(other);
				if (mine < theirs)
				{
					visit(pole, other, part, LinkDigest.Chain(mine, unchecked((long)theirs)));
				}
			}
		}
	}
}
