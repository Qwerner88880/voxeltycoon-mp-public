namespace VoxelTycoonMP.Net;

// Мост или тоннель в сообщении о стройке путей: ассет, позиция, поворот, высота и вид пути.
public class BridgeSegmentDto
{
	public int AssetId;

	public int X;

	public int Y;

	public int Z;

	public int Rotation;

	public int BridgeType;

	public int TrackType;

	public int Height;

	public bool IsTunnel;
}
