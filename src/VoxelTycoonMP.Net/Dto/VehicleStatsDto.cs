namespace VoxelTycoonMP.Net;

// Статистика машины в снимке: перевезено, заработано, расходы, пробег.
public class VehicleStatsDto
{
	public int VehicleId;

	public IntCounterDto Transferred;

	public DoubleCounterDto Money;

	public DoubleCounterDto RunningCosts;

	public DoubleCounterDto Distance;
}
