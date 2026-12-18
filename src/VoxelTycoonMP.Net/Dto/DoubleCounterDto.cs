namespace VoxelTycoonMP.Net;

// Счётчик статистики игры с дробными значениями: данные по дням, текущая позиция, сумма за всё время.
public class DoubleCounterDto
{
	public int CurrentDay;

	public int CurrentIndex;

	public double[] Data;

	public double Lifetime;
}
