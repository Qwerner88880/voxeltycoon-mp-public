using Newtonsoft.Json;

namespace VoxelTycoonMP.Net;

// Пакет позиций в JSON: номер снимка, мир, время снимка и список машин.
public class VehiclePositionsPacketDto
{
	[JsonProperty("fv")]
	public byte FormatVersion = 1;

	[JsonProperty("wid")]
	public string WorldInstanceId;

	[JsonProperty("q")]
	public long SnapshotSeq;

	[JsonProperty("t")]
	public float CaptureTime;

	[JsonProperty("g")]
	public byte GameSpeed;

	[JsonProperty("vs")]
	public VehiclePositionV2Dto[] Vehicles;
}
