using System.Collections.Concurrent;

namespace VoxelTycoonMP.Net;

// Запись HostPeerRegistry об одном подключённом игроке.
public sealed class HostPeerState
{
	public int PeerKey;

	public string PlayerName = "";

	public string JoinNonce = "";

	// >0: запись пережила дисконнект ради реконнекта (TickCount64-дедлайн, мс);
	// 0 — обычная запись. Свипается SweepExpiredRecovery
	public long RecoveringUntil;

	// ключ записи в ModEntry._disconnectWaiting на момент обрыва: по нему опоздавший
	// PlayerLeaving узнаёт, что этого пира уже успели поставить в ожидание возврата
	public string RecoveryKey = "";

	public string CompanyGuid = "";

	public string ClientSaveHash = "";

	public HostPeerPhase Phase;

	// когда начался вход (UTC): «хост занят другим входом» не держится дольше разумного, если гость завис
	public System.DateTime OpenedAtUtc = System.DateTime.UtcNow;

	public readonly ConcurrentQueue<string> Replay = new();

	// Оценка удерживаемых replay-строк в символах UTF-16 (≈ байтах памяти*2):
	// Count ограничивает только число кадров; без байтового лимита один
	// допущенный гость мог положить в очередь десятки ГиБ.
	public long ReplayBytes;

	// лок парковки/дрейна replay-очереди: отдельное поле, а не сама очередь —
	// очередь публична (Replay.IsEmpty/Count читают без лока NetSession.Send,
	// HasReplayRemaining), и будущий внешний lock на ней взаимоблокировался бы
	// с дренированием FlushReplay. internal: берут только HostPeerRegistry.EnqueueReplay/FlushReplay
	internal readonly object ReplayGate = new();

	// ответы об участках собирает свой поток на каждый запрос: части двух ответов не должны перемешаться
	internal readonly object ZoneAnswerGate = new();

	public volatile bool ReplayOverflow;

	public volatile bool IntentionalLeave;
}
