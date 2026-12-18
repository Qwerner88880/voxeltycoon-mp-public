using System;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Граница поставки по контракту: приём груза в хранилище здания Заказчика из хранилища
// другой компании. Источником может быть машина, склад или станционный буфер; передача
// внутри одной компании поставкой не считается.
internal static class ContractDelivery
{
	internal struct State
	{
		public bool Valid;

		public string SupplierGuid;

		public string CustomerGuid;

		public int ItemId;

		public double TransitDays;

		public float Fill;

		// Ключ визита источника: машина — её unit ID, склад/станция — storage ID.
		// Нужен, чтобы один визит с несколькими cargo дал один прирост, а не N.
		public string VisitKey;
	}

	// true — принятие груза разрешено; false — его блокирует действующий контракт.
	internal static bool Allow(Building target, NodeStoragePair source, IStorageTransaction transaction, out State state)
	{
		state = default;
		try
		{
			if (!ContractRegistry.Active || target == null || target.Company == null)
			{
				return true;
			}
			if (transaction is not ItemTransaction itemTransaction || itemTransaction.Item == null)
			{
				return true;
			}
			string customerGuid = DepositRules.GuidOf(target.Company);
			string supplierGuid = SourceOwnerGuid(source);
			if (string.IsNullOrEmpty(customerGuid) || string.IsNullOrEmpty(supplierGuid) || customerGuid == supplierGuid)
			{
				return true;
			}
			int itemId = itemTransaction.Item.AssetId;
			if (ContractRegistry.IsBlocked(customerGuid, itemId, supplierGuid))
			{
				return false;
			}
			if (!HostOrSolo())
			{
				return true;
			}
			double now = ContractRegistry.NowDays();
			var time = LazyManager<TimeManager>.Current;
			double transitDays = time == null
				? 0.0
				: (time.WorldTimeAsDouble - itemTransaction.Cargo.SpawnTime) * TimeManager.GameDaysPerSecond;
			float fill = 1f;
			VehicleUnit vehicleUnit = source.Storage as VehicleUnit;
			if (vehicleUnit != null)
			{
				var unitStorage = vehicleUnit.Storage;
				if (unitStorage != null && unitStorage.Capacity > 0)
				{
					fill = ContractRegistry.VisitFill(vehicleUnit.GetInstanceID(), unitStorage.Count, unitStorage.Capacity, now);
				}
			}
			string visitKey = source.Storage == null
				? null
				: vehicleUnit != null ? "v:" + vehicleUnit.GetInstanceID() : "s:" + source.Storage.StorageId;
			state = new State
			{
				Valid = true,
				SupplierGuid = supplierGuid,
				CustomerGuid = customerGuid,
				ItemId = itemId,
				TransitDays = transitDays,
				Fill = fill,
				VisitKey = visitKey
			};
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ContractDelivery.Allow", swallowed);
		}
		return true;
	}

	internal static void Record(State state)
	{
		if (!state.Valid || !HostOrSolo())
		{
			return;
		}
		ContractRegistry.OnDeliveryVisit(state.SupplierGuid, state.CustomerGuid, state.ItemId, state.TransitDays,
			new ContractRegistry.DeliveryVisit { Fill = state.Fill, Key = state.VisitKey });
	}

	private static bool HostOrSolo()
	{
		var net = ModEntry.Net;
		return net == null || !net.IsActive || net.IsHost;
	}

	// Поставщик — владелец источника: машины, здания или станционного буфера. Для машины
	// приоритет у её компании, потому что узел станции принадлежит владельцу станции.
	private static string SourceOwnerGuid(NodeStoragePair source)
	{
		return DepositRules.GuidOf(SourceCompany(source));
	}

	internal static Company SourceCompany(NodeStoragePair source)
	{
		if (source.Storage is VehicleUnit unit)
		{
			return unit.Vehicle?.Company;
		}
		var building = source.Node?.Building;
		if (building != null)
		{
			return building.Company;
		}
		return source.Storage is Building sourceBuilding ? sourceBuilding.Company : null;
	}
}
