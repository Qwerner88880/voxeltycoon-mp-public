namespace VoxelTycoonMP.Net;

// Содержимое одного хранилища (здания или вагона) в снимке производства.
public class StorageEntryDto
{
	public BuildingRefDto Building;

	public int VehicleId;

	public int UnitIndex;

	public int ItemId;

	public int Count;

	public int StorageTargetId;

	public float WearTime;

	public CargoEntryDto[] Cargoes;

	// F041: сколько ВСЕГО различных маршрутизированных групп увидел хост в этом складе,
	// независимо от лимита записи. 0 (поле опущено компактной схемой) = routed-груза нет
	// либо старый хост без счётчика. Больше, чем пришло в Cargoes (включая Cargoes=null),
	// — захват обрезан: клиент не считает его полным и добивается сходимости
	// (IsPartialCapture в RoutedCargoCapture), вместо тихой вечной разницы.
	public int RoutedGroupTotal;
}
