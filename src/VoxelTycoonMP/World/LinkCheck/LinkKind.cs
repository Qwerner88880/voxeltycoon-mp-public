using System;
using System.Collections.Generic;

namespace VoxelTycoonMP;

/// <summary>Вид данных, которых не видит сверка построек: светофоры, провода, владельцы, маршруты.</summary>
internal abstract class LinkKind
{
	/// <summary>Имя вида в сообщениях и в логе.</summary>
	internal abstract string Name { get; }

	/// <summary>Имя для отчёта игрока.</summary>
	internal abstract string Title { get; }

	/// <summary>Участок — машина, а не квадрат мира: списка предметов нет, хост сразу шлёт расписание.</summary>
	internal virtual bool ByVehicle => false;

	/// <summary>false — обойти не удалось: такой отпечаток нельзя ни рассылать, ни сравнивать.</summary>
	internal abstract bool Scan(LinkDigest digest);

	/// <summary>Предметы названных участков строками «место=значение».</summary>
	internal virtual HashSet<string> ItemsIn(HashSet<int> parts)
	{
		return new HashSet<string>();
	}

	/// <summary>Чего не хватает гостю и что у него лишнее.</summary>
	internal virtual void Compare(HashSet<string> host, HashSet<string> local, List<string> missing, List<string> extra)
	{
		foreach (string item in host)
		{
			if (!local.Contains(item))
			{
				missing.Add(item);
			}
		}
		foreach (string item in local)
		{
			if (!host.Contains(item))
			{
				extra.Add(item);
			}
		}
	}

	/// <summary>Гость: привести предметы к хостовым.</summary>
	internal virtual void Repair(List<string> missing, List<string> extra)
	{
	}

	internal static LinkKind[] All()
	{
		return new LinkKind[] { new SignalLinks(), new WireLinks(), new OwnerLinks(), new RouteLinks() };
	}

	internal static LinkKind Find(LinkKind[] kinds, string name)
	{
		return Array.Find(kinds, kind => kind.Name == name);
	}
}
