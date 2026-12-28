namespace VoxelTycoonMP.Net;

/// <summary>Что хост делает с входящим гостем до отправки мира (Reason сообщения JoinStatus).</summary>
internal static class JoinPhase
{
	/// <summary>Гость не в списке доверенных: хост видит запрос и ещё не ответил.</summary>
	public const string WaitingHost = "waiting_host";

	/// <summary>Хост ещё передаёт мир другому игроку, гость следующий.</summary>
	public const string Queue = "queue";

	/// <summary>Гость допущен, хост сохраняет и сжимает мир.</summary>
	public const string Preparing = "preparing";
}
