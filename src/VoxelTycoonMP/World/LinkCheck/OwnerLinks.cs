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
				items.Add($"{PlaceOf(building)}={OwnerOf(building)}");
			}
		});
		return items;
	}

	internal override void Compare(HashSet<string> host, HashSet<string> local, List<string> missing, List<string> extra)
	{
		var mine = OwnersByPlace(local);
		foreach (var pair in OwnersByPlace(host))
		{
			if (pair.Value >= 0 && mine.TryGetValue(pair.Key, out int owner) && owner != pair.Value)
			{
				missing.Add($"{pair.Key}={pair.Value}");
			}
		}
	}

	internal override void Repair(List<string> missing, List<string> extra)
	{
		var owners = new Dictionary<ulong, byte>();
		foreach (string item in missing)
		{
			if (LinkRef.TrySplit(item, out string place, out int owner) && LinkRef.Parse(place) is { } at && owner is >= 0 and <= byte.MaxValue)
			{
				owners[LinkRef.Hash(at)] = (byte)owner;
			}
		}
		var found = new List<Building>();
		ForEach((building, part) =>
		{
			if (owners.ContainsKey(LinkRef.Hash(building)))
			{
				found.Add(building);
			}
		});
		foreach (var building in found)
		{
			byte owner = owners[LinkRef.Hash(building)];
			var company = CompanyResolver.Resolve(owner);
			if (company != null || owner == 0)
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
				// прямой рельс и дуга на стрелке стоят на одном месте: хозяин у них один, иначе не разобрать, где чей
				owners[place] = owners.TryGetValue(place, out int known) && known != owner ? -1 : owner;
			}
		}
		return owners;
	}

	// без формы пути: у моста она посчитана у сторон по-разному, а хозяину безразлична
	private static string PlaceOf(Building building)
	{
		var at = building.Position;
		return $"{building.AssetId}@{at.X},{at.Y},{at.Z},{(int)building.Rotation},0";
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
