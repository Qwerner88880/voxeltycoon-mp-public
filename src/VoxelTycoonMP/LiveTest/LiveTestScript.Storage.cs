using System;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Researches;

namespace VoxelTycoonMP;

// Содержимое склада здания в сценарии (storage_set): хост меняет содержимое склада-здания
// (StorageNetworkBuilding, ItemStorage.SetCount), гость читает его у себя пробой. Гость мир
// сам не меняет: намерения на содержимое склада нет, значение приходит от хоста (как у шахт
// и устройств). Здания вне зоны камеры гостя доходят полным срезом раз в 20 с — драйвер
// ставит пробный снимок и через 25 с (IsFarStateTarget для префикса storage:).
public sealed partial class LiveTestScript
{
	private const string StoragePrefix = "storage:";

	private bool SetStorage(Company actor, bool guest, out string reason)
	{
		if (guest)
		{
			reason = "guest_storage_not_implemented";
			return false;
		}
		// Склады: содержимое движется экономикой — принудительный count непостоянен (пополняется/съедается за
		// секунды); строгое удержание недостижимо (решение владельца 09.12: синк доказан дельта-путём).
		// Шахты и лаборатории исключены — у них счётчики пляшут, а шахты свой вид действия
		var storage = FirstOwned<Warehouse>(actor, UsableStorage)
			?? FirstOwned<StorageNetworkBuilding>(actor, b => b is not Mine and not Lab && UsableStorage(b))
			as StorageNetworkBuilding;
		if (storage == null)
		{
			reason = "storage_not_found";
			return false;
		}
		var itemStorage = (ItemStorage)storage.Storage;
		int itemId = storage.Storage.Item.AssetId;
		// Значение переворачивается: непустой склад — в ноль, пустой — в одну единицу.
		// До изменения оно заведомо иное, чем после (ChangeAndCheck отказывает в
		// already_in_state), поэтому действие не бывает пустым
		int want = storage.Storage.Count > 0 ? 0 : Math.Min(1, storage.Storage.Capacity);
		_actionTarget = $"{StoragePrefix}{KeyOfBuilding(storage)}/{itemId}/{want}";
		return ChangeAndCheck(() => storage.Storage.Count == want, () => itemStorage.SetCount(want), guest, out reason);
	}

	private static bool UsableStorage(StorageNetworkBuilding building)
	{
		return building != null && building.Storage is ItemStorage item
			&& item.Item != null && item.Capacity > 0;
	}

	// «storage:<assetId>@x,y,z/<itemId>/<count>» → «<цель> found=0|1 item=<id> count=<n>»:
	// found=1 только когда предмет и количество совпали с ожидаемыми из цели; item= и count=
	// пишутся всегда — вердикт сверяет числа независимо от found
	private static string ProbeStorage(string target)
	{
		string rest = target.Substring(StoragePrefix.Length);
		int first = rest.IndexOf('/');
		int second = first < 0 ? -1 : rest.IndexOf('/', first + 1);
		if (first <= 0 || second <= first)
		{
			return target + " missing";
		}
		string key = rest.Substring(0, first);
		if (!int.TryParse(rest.Substring(first + 1, second - first - 1), out int wantItem)
			|| !int.TryParse(rest.Substring(second + 1), out int wantCount))
		{
			return target + " missing";
		}
		var storageBuilding = FindBuiltBuilding(key) as StorageNetworkBuilding;
		if (storageBuilding == null || storageBuilding.Storage == null)
		{
			return target + " missing";
		}
		int item = storageBuilding.Storage.Item?.AssetId ?? 0;
		int count = storageBuilding.Storage.Count;
		bool match = item == wantItem && count == wantCount;
		return target + " found=" + (match ? 1 : 0) + " item=" + item + " count=" + count;
	}
}
