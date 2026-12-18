namespace VoxelTycoonMP.Net;

// Маршрут в сообщении: имя, цвет, задачи и машины на нём.
public class RouteDto
{
	public int Id;

	public string Name;

	public float ColorR;

	public float ColorG;

	public float ColorB;

	public int TraverseOrder;

	public RouteTaskDto[] Tasks;

	public int[] VehicleIds;

	public bool Removed;

	// id маршрута заведён клиентом локально (игра нумерует по max+1 у каждой стороны отдельно, поэтому
	// такой id может совпасть с чужим маршрутом хоста): хост не должен считать его своим
	public bool ClientCreated;
}
