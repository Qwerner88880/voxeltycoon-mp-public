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

	// С обновления 25.12 позиция в расписании — это пара TaskIndex + направление
	// обхода; MoveTask/RemoveTask меняют её на стороне автора правки. Без этих
	// полей хост восстанавливал свою старую позицию и переводил машину на чужую задачу.
	public int TaskIndex;

	public bool TraverseOrderInversed;

	public RouteTaskDto[] Tasks;

	public int[] VehicleIds;

	public bool Removed;

	// id маршрута заведён клиентом локально (игра нумерует по max+1 у каждой стороны отдельно, поэтому
	// такой id может совпасть с чужим маршрутом хоста): хост не должен считать его своим
	public bool ClientCreated;
}
