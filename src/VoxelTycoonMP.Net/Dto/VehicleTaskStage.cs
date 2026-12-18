namespace VoxelTycoonMP.Net;

// Стадия выполнения расписания: едет в депо, в пути, прибыла, разгрузка, погрузка, ожидание, переоборудование, стоянка в депо.
public enum VehicleTaskStage
{
	None,
	GoDepot,
	Transit,
	Arrived,
	Unloading,
	Loading,
	TransferIdle,
	Waiting,
	Refitting,
	DepotStop
}
