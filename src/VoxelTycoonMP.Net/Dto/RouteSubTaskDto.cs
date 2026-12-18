namespace VoxelTycoonMP.Net;

// Подзадача остановки в расписании: погрузка, разгрузка, ожидание, переоборудование.
public class RouteSubTaskDto
{
	public int Kind;

	public int LoadMode;

	public int UnloadMode;

	public float WaitDelay;

	public int RefitItemId;

	public int[] UnitIndexes;
}
