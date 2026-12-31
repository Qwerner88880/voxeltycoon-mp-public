using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Счётчики отложенных подтверждений за сетевую партию — для строк DEFERRED HEALTH и FRAME FREEZE.
internal sealed class DeferredStats
{
	private static readonly SessionData<DeferredStats> Session = new();

	internal static DeferredStats Current => Session.Current;

	// зависимость появилась: следующий проход не ждёт обычной паузы
	public bool Poked;

	public long Expired, ReadyApplied, Skipped, LegacyHandled;

	public float MaxPassMs, LastPassMs, MaxOpMs;
}
