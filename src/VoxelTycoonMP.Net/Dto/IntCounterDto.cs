namespace VoxelTycoonMP.Net;

// Счётчик статистики игры с целыми значениями: данные по дням, текущая позиция, сумма за всё время.
public class IntCounterDto
{
	public int CurrentDay;

	public int CurrentIndex;

	public long[] Data;

	public long Lifetime;
}
