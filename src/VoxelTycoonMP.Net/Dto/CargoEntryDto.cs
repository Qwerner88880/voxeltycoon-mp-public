namespace VoxelTycoonMP.Net;

// Партия груза с маршрутом «станция — станция» внутри хранилища (для снимков производства).
public class CargoEntryDto
{
	public BuildingRefDto SourceStation;

	public BuildingRefDto TargetStation;

	public int RouteIndex;

	public float SpawnTime;

	public int Count;
}
