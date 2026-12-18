using Newtonsoft.Json;

namespace VoxelTycoonMP.Net;

// Позиция машины в JSON-формате второй версии: с отметкой времени снимка и скоростью игры.
// Только LegacyDead-JSON-путь (№97: приёмник совместимости): хост позиции больше не
// строит — захват идёт сразу в стековую PositionEntry (VehiclePositionStream.Host).
public class VehiclePositionV2Dto
{
	[JsonProperty("i")]
	public int VehicleId;

	[JsonProperty("fc")]
	public TrackRefDto Front;

	[JsonProperty("fp")]
	public float FrontPos;

	[JsonProperty("rc")]
	public TrackRefDto Rear;

	[JsonProperty("rp")]
	public float RearPos;

	[JsonProperty("f")]
	public bool Flipped;

	[JsonProperty("v")]
	public float Velocity;

	[JsonProperty("s")]
	public bool Stopped;

	[JsonProperty("t")]
	public float CaptureTime;

	[JsonProperty("g")]
	public byte GameSpeed;

	[JsonProperty("hst")]
	public bool HasStateStamp;
}
