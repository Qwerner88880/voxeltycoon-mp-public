namespace VoxelTycoonMP.Net;

// Статистика станции в снимке: обработано грузов, заработано, обслужено машин.
public class StationStatsDto
{
	public BuildingRefDto Building;

	public IntCounterDto Processed;

	public DoubleCounterDto Money;

	public IntCounterDto Serviced;
}
