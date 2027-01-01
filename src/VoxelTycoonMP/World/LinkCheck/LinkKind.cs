using System;
using System.Collections.Generic;

namespace VoxelTycoonMP;

/// <summary>Вид данных, которых не видит сверка построек: светофоры, провода, владельцы, маршруты, рельеф.</summary>
internal abstract class LinkKind
{
	/// <summary>Имя вида в сообщениях и в логе.</summary>
	internal abstract string Name { get; }

	/// <summary>Имя для отчёта игрока.</summary>
	internal abstract string Title { get; }

	/// <summary>Расхождение уводит поезда не туда: такие виды хост сверяет вдвое чаще остальных.</summary>
	internal virtual bool Urgent => false;

	/// <summary>Участок — машина, а не квадрат мира: списка предметов нет, хост сразу шлёт расписание.</summary>
	internal virtual bool ByVehicle => false;

	/// <summary>Сколько предметов чинить за раз, чтобы большое расхождение не остановило кадр.</summary>
	internal virtual int RepairsPerAnswer => 100;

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
		return new LinkKind[] { new SignalLinks(), new WireLinks(), new OwnerLinks(), new RouteLinks(), new TerrainLinks() };
	}

	/// <summary>Очередь сверки: между двумя прочими видами проходят все срочные.</summary>
	internal static LinkKind[] CheckOrder(LinkKind[] kinds)
	{
		var order = new List<LinkKind>();
		foreach (var ordinary in Array.FindAll(kinds, kind => !kind.Urgent))
		{
			order.AddRange(Array.FindAll(kinds, kind => kind.Urgent));
			order.Add(ordinary);
		}
		return order.ToArray();
	}

	internal static LinkKind Find(LinkKind[] kinds, string name)
	{
		return Array.Find(kinds, kind => kind.Name == name);
	}
}
