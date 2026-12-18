namespace VoxelTycoonMP.Net;

// Всё, что у здания есть сверх «ассет + позиция»: город, платформы станции, выезды депо, встроенные и соседние пути.
public class BuildingExtraDto
{
	public int CityId = -1;

	public TrackRefDto DepotSpawn;

	public TrackRefDto DepotDespawn;

	public TrackRefDto[] ConveyorSpawnConnections;

	public BuildingRefDto ConnectorStorage;

	public PlatformDto[] StationPlatforms;

	public int StationWidth;

	public int StationLength;

	public string LocationName;

	public TrackSegmentDto[] EmbeddedTracks;

	public TrackSegmentDto[] RemovedEmbeddedTracks;

	public TrackKind EmbeddedTrackKind;

	public TrackSegmentDto[] NeighborTracks;

	public TrackKind NeighborTrackKind;
}
