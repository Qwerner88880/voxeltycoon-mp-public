using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Место постройки в предмете сверки: «ассет@x,y,z,поворот,форма». Форма различает прямой рельс и
/// дугу, которые на стрелке лежат в одной клетке.</summary>
internal static class LinkRef
{
	private const int Fields = 5;

	private const ulong Seed = 17;

	internal static string Of(Building building)
	{
		var place = BuildCapture.RefOf(building);
		return $"{place.AssetId}@{place.X},{place.Y},{place.Z},{place.Rotation},{place.Shape}";
	}

	internal static ulong Hash(Building building)
	{
		var at = building.Position;
		return Hash(LinkDigest.Chain(Seed, building.AssetId), at.X, at.Y, at.Z, (int)building.Rotation);
	}

	internal static ulong Hash(BuildingRefDto place)
	{
		return Hash(Seed, place);
	}

	internal static ulong Hash(ulong hash, BuildingRefDto place)
	{
		return Hash(LinkDigest.Chain(hash, place.AssetId), place.X, place.Y, place.Z, place.Rotation);
	}

	private static ulong Hash(ulong hash, int x, int y, int z, int rotation)
	{
		hash = LinkDigest.Chain(hash, x);
		hash = LinkDigest.Chain(hash, y);
		hash = LinkDigest.Chain(hash, z);
		return LinkDigest.Chain(hash, rotation);
	}

	/// <summary>null — строка не похожа на место.</summary>
	internal static BuildingRefDto Parse(string text)
	{
		int at = text?.IndexOf('@') ?? -1;
		if (at <= 0 || !int.TryParse(text.Substring(0, at), out int asset))
		{
			return null;
		}
		string[] parts = text.Substring(at + 1).Split(',');
		var numbers = new int[Fields];
		for (int i = 0; i < Fields; i++)
		{
			if (parts.Length != Fields || !int.TryParse(parts[i], out numbers[i]))
			{
				return null;
			}
		}
		return new BuildingRefDto
		{
			AssetId = asset,
			X = numbers[0],
			Y = numbers[1],
			Z = numbers[2],
			Rotation = numbers[3],
			Shape = numbers[4]
		};
	}

	/// <summary>Предмет «место=значение»: значение — после последнего «=».</summary>
	internal static bool TrySplit(string item, out string place, out int value)
	{
		int at = item.LastIndexOf('=');
		place = at > 0 ? item.Substring(0, at) : null;
		value = 0;
		return place != null && int.TryParse(item.Substring(at + 1), out value);
	}
}
