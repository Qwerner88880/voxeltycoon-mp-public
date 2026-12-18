namespace VoxelTycoonMP.Net;

// Платформа станции в сообщении: две остановки и пути между ними.
public class PlatformDto
{
	public TrackRefDto Stop1;

	public TrackRefDto Stop2;

	public BuildingRefDto[] Tracks;
}
