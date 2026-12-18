using System;
using System.Collections.Generic;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// F041: накопитель маршрутизированных групп для DTO захвата склада. Раньше захват
// обрезался 48 группами МОЛЧА: хост складывал в запись первые 48 групп, остальные
// терялись, клиент перестраивал склад по неполному набору и TopUpPlainCargoes
// заливал разницу plain-грузом — расхождение жило неограниченно долго (полный срез
// 20с, ресинки и точечные снапшоты шли через тот же обрезанный захват).
//
// Контракт после правки:
//  1) лимит записи — ЕМКОСТЬ склада (групп ≤ грузов ≤ Capacity — инвариант игры:
//     ItemStorage.TryAcceptTransaction пускает груз только при RemainingCapacity>0,
//     ItemStorage.cs:114), то есть в реальном мире захват ПОЛОН по построению;
//  2) HardGroupCap — предохранитель провода для экзотических Capacity (моды):
//     запись не пухнет сверх константы байт;
//  3) TotalGroups считает КАЖДУЮ представимую группу (с валидными рефами станций),
//     даже не поместившуюся в запись: DTO несёт честное «всего», и клиент по
//     IsPartialCapture знает, что захват неполон, и добивается сходимости.
//     Грузы БЕЗ валидных рефов станций в TotalGroups НЕ входят: они недоставляемы
//     в принципе (нечего сериализовать) — их учёт сделал бы клиент вечно «неполным»
//     при принципиально не сходящемся ресинке.
// Класс сознательно без игровых типов (Cargo/ItemStorage) — чистое ядро решения
// проверяется patchtest напрямую (--cargo, раздел F041).
public sealed class RoutedCargoCapture
{
	/// <summary>Жёсткий потолок групп в одной записи: байтовый предохранитель
	/// для модовых Capacity (ванильные ёмкости далеко ниже). ~1024 группы ×
	/// ~110Б JSON ≈ 113КБ — в пределах SNS-лимита кадра 512КБ.</summary>
	public const int HardGroupCap = 1024;

	private readonly Dictionary<long, CargoEntryDto> _byRoute = new();

	private readonly List<CargoEntryDto> _entries = new();

	private readonly int _maxGroups;

	private int _totalGroups;

	public RoutedCargoCapture(int maxGroups)
	{
		_maxGroups = Math.Max(1, maxGroups);
	}

	/// <summary>Лимит групп записи для склада: min(ёмкость, предохранитель).
	/// Ёмкость ≤ 0 (неизвестна/битый SharedData) — только предохранитель.</summary>
	public static int EffectiveGroupCap(int storageCapacity)
	{
		return storageCapacity <= 0 ? HardGroupCap : Math.Min(storageCapacity, HardGroupCap);
	}

	/// <summary>Захват записи неполон: хост видел больше групп, чем довёз.
	/// Согласован с записью хоста (CopyTo) — оба потребителя одного контракта,
	/// как и FoldRoutedCargo для хэша. total=0 — полный (routed-груза нет или
	/// старый хост без счётчика: ложных срабатываний на старом проводе нет).</summary>
	public static bool IsPartialCapture(StorageEntryDto entry)
	{
		return entry != null && entry.RoutedGroupTotal > 0 && entry.RoutedGroupTotal > (entry.Cargoes?.Length ?? 0);
	}

	/// <summary>Различных представимых групп (включая не поместившиеся в запись).</summary>
	public int TotalGroups => _totalGroups;

	/// <summary>Групп, помещённых в запись.</summary>
	public int CapturedGroups => _entries.Count;

	/// <summary>Слить группы в DTO: массив записей (null — групп нет) + счётчик «всего».</summary>
	public void CopyTo(StorageEntryDto entry)
	{
		if (entry == null)
		{
			return;
		}
		entry.Cargoes = _entries.Count != 0 ? _entries.ToArray() : null;
		entry.RoutedGroupTotal = _totalGroups;
	}

	/// <summary>Учесть груз своей группы: первая встреча — новая группа (растёт и
	/// TotalGroups, и — пока есть место — запись), повторы сливаются в Count с
	/// минимальным SpawnTime, как и до F041.</summary>
	public void Add(long routeKey, BuildingRefDto sourceStation, BuildingRefDto targetStation, int routeIndex, float spawnTime)
	{
		if (_byRoute.TryGetValue(routeKey, out var captured))
		{
			captured.Count++;
			if (spawnTime < captured.SpawnTime)
			{
				captured.SpawnTime = spawnTime;
			}
			return;
		}
		_totalGroups++;
		var created = new CargoEntryDto
		{
			SourceStation = sourceStation,
			TargetStation = targetStation,
			RouteIndex = routeIndex,
			SpawnTime = spawnTime,
			Count = 1
		};
		// в индексе — ВСЕГДА: грузы непоместившейся группы продолжают сливаться в свой
		// счётчик и не наращивают TotalGroups повторно (иначе счётчик соврал бы вверх)
		_byRoute[routeKey] = created;
		if (_entries.Count < _maxGroups)
		{
			_entries.Add(created);
		}
	}
}
