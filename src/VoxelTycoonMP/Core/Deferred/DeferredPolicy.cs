using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Числа и решения отложенной работы без мира и без сети: очереди, сроки, квоты, бюджет кадра.
internal static class DeferredPolicy
{
	internal const float RetrySeconds = 10f;

	// TTL отложенных команд и подтверждений
	internal const float TtlSeconds = 300f;

	internal const int Cap = 64;

	// Один гость не должен занимать всю общую очередь: при 16 на пира
	// четыре пира всё ещё могут заполнить глобальный cap, но не один.
	internal const int CommandPeerCap = 16;

	internal const long CommandByteLimit = 8L * 1024 * 1024;

	internal const long CommandPeerByteLimit = 4L * 1024 * 1024;

	// бюджет одного прохода применения отложенного
	internal const int SliceMaxOps = 8;

	internal const float SliceBudgetSeconds = 0.004f;

	internal static bool ShouldExpire(float firstEnqueuedAt, float now)
	{
		return now - firstEnqueuedAt >= TtlSeconds;
	}

	internal static bool ShouldRunRetry(bool commandsBlocked, int pendingCount, float now, float lastRetryAt)
	{
		if (commandsBlocked || pendingCount == 0)
		{
			return false;
		}
		return now - lastRetryAt >= RetrySeconds;
	}

	internal static bool ShouldRetryInContext(bool canSubmitCommands, HostPeerPhase? phase)
	{
		return canSubmitCommands && phase == HostPeerPhase.Ready;
	}
}
