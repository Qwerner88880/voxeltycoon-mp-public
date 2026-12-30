namespace VoxelTycoonMP.Net;

// Машина в сообщении: id, поезд или автомобиль, компания, имя, депо и состав.
public class VehicleDto
{
	public int Id;

	public bool IsTrain;

	public byte CompanyId;

	public string Name;

	public BuildingRefDto Depot;

	public VehicleConsistItemDto[] Consist;

	public float BuyTime;

	// VehicleServiceFrequency игры: как часто машина заезжает на обслуживание
	public byte ServiceFrequency;
}
