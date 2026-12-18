namespace VoxelTycoonMP.Net;

// Задача расписания: станция или депо, платформы и подзадачи.
public class RouteTaskDto
{
	public int Kind;

	public BuildingRefDto Building;

	public int[] PlatformIndexes;

	public int Behavior;

	public RouteSubTaskDto[] SubTasks;
}
