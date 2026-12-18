namespace VoxelTycoonMP.Net;

// Позиция машины в старом (JSON) формате: голова, хвост, скорость.
public class VehiclePositionDto
{
	public int VehicleId;

	public VehicleBoundDto Front;

	public VehicleBoundDto Rear;

	public bool Flipped;

	public float Velocity;
}
