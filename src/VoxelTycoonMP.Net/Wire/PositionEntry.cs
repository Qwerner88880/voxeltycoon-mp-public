namespace VoxelTycoonMP.Net;

// Позиция одной машины в пакете позиций: где на пути находятся голова и хвост, скорость, флаги.
public struct PositionEntry
{
	public int VehicleId;

	public float FrontPos;

	public float Velocity;

	public bool Flipped;

	public bool Stopped;

	public bool HasStateStamp;

	public int FrontAssetId;

	public int FrontX;

	public int FrontY;

	public int FrontZ;

	public byte FrontRotation;

	public byte FrontConnectionIndex;

	public bool HasRear;

	public float RearPos;

	public int RearAssetId;

	public int RearX;

	public int RearY;

	public int RearZ;

	public byte RearRotation;

	public byte RearConnectionIndex;

	public int FrontShape;

	public int RearShape;
}
