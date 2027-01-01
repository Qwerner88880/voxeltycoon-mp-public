using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Счётчики окна для HOST HEALTH и POS HEALTH. Новый мир считает с нуля: счётчик позиций у него свой.
internal sealed class HealthCounters
{
	private static readonly WorldSessionData<HealthCounters> Session = new();

	internal static HealthCounters Current => Session.Current;

	public float HostPumpMaxMs, LastHostLogAt, LastPositionLogAt;

	public int HostPumpMaxBatch, Gen0, Gen1, Gen2;

	// кадры окна: FPS хоста ограничивает частоту отправки позиций
	public int HostFrames;

	public long PositionsQueuedLast;
}
