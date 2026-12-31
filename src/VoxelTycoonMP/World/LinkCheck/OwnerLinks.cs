using System;
using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Чьи постройки. Сверка построек видит, что здание стоит, но не чьё оно. Предмет — «постройка=номер
/// компании»; здания, которого у одной из сторон нет, здесь не касаемся.</summary>
internal sealed class OwnerLinks : LinkKind
{
	internal override string Name => "own";

	internal override string Title => "владельцы построек";

	internal override bool Scan(LinkDigest digest)
	{
		ForEach((building, part) => digest.Add(part, LinkDigest.Chain(LinkRef.Hash(building), OwnerOf(building))));
		return true;
	}

	internal override HashSet<string> ItemsIn(HashSet<int> parts)
	{
		var items = new HashSet<string>();
		ForEach((building, part) =>
		{
			if (parts.Contains(part))
			{
				items.Add($"{LinkRef.Of(building)}={OwnerOf(building)}");
			}
		});
		return items;
	}

	internal override void Compare(HashSet<string> host, HashSet<string> local, List<string> missing, List<string> extra)
	{
		var mine = OwnersByPlace(local);
		foreach (var pair in OwnersByPlace(host))
		{
			// две постройки на одном месте неразличимы: чью из них менять, неизвестно
			if (pair.Value >= 0 && mine.TryGetValue(pair.Key, out int owner) && owner >= 0 && owner != pair.Value)
			{
				missing.Add($"{pair.Key}={pair.Value}");
			}
		}
	}

	internal override void Repair(List<string> missing, List<string> extra)
	{
		foreach (string item in missing)
		{
			if (!LinkRef.TrySplit(item, out string place, out int owner) || owner > byte.MaxValue)
			{
				continue;
			}
			var building = BuildCapture.FindByRef(LinkRef.Parse(place));
			var company = CompanyResolver.Resolve((byte)owner);
			if (building != null && (company != null || owner == 0))
			{
				Assign(building, company);
			}
		}
	}

	// пути, которые здание поставило само, принадлежат тому же, кому и оно
	private static void Assign(Building building, Company company)
	{
		building.Company = company;
		for (int i = 0; i < building.ChildrenCount; i++)
		{
			building.GetChild(i).Company = company;
		}
	}

	private static Dictionary<string, int> OwnersByPlace(HashSet<string> items)
	{
		var owners = new Dictionary<string, int>();
		foreach (string item in items)
		{
			if (LinkRef.TrySplit(item, out string place, out int owner))
			{
				owners[place] = owners.ContainsKey(place) ? -1 : owner;
			}
		}
		return owners;
	}

	private static int OwnerOf(Building building)
	{
		return building.Company?.Id ?? 0;
	}

	private static void ForEach(Action<Building, int> visit)
	{
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < buildings.Count; i++)
		{
			var building = buildings[i];
			if (WorldZones.IsTracked(building))
			{
				visit(building, WorldZones.ZoneKey(building.Position.X, building.Position.Z));
			}
		}
	}
}
