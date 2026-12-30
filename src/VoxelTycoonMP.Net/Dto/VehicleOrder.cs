namespace VoxelTycoonMP.Net;

// Приказ машине из её окна или из списка парка. Кнопки игры меняют только копию машины у нажавшего.
public enum VehicleOrder : byte
{
	None = 0,
	GoToDepot = 1,
	CancelDepot = 2,
	SkipStop = 3,
	TurnAround = 4,
	PassSignal = 5,
	RemoveWreck = 6,
	ServiceFrequency = 7
}
