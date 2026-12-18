using System;

namespace VoxelTycoonMP.Net;

// Steam отказался принять кадр из-за лимита отправки — кадр нужно повторить позже, соединение живо.
public sealed class SnsSendLimitException : Exception
{
	public SnsSendLimitException(string message)
		: base(message)
	{
	}
}
