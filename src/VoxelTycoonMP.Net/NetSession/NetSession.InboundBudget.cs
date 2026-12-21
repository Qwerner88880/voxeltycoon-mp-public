using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;

namespace VoxelTycoonMP.Net;

// Верхняя граница входящего JSON и очередей Inbox. Раньше Inbox был неограниченной
// ConcurrentQueue<string>: один допущенный гость мог завалить главный поток и память.
// Inbox остаётся BCL-очередью (он лежит в AppDomain-слоте), а учёт байт/сообщений —
// отдельные BCL-массивы под общим AppDomain-gate.
public partial class NetSession
{
	internal const int InboundJsonMaxBytes = 8 * 1024 * 1024;

	// Транспорт режет кадр гостя ДО выделения payload: ошибка цены кадра не должна
	// обходиться бесплатно. Хост→клиент сохраняет старый лимит 32 МиБ (сейв-чанки).
	internal const int InboundGuestFrameMaxBytes = InboundJsonMaxBytes;

	internal const int InboundJsonMaxDepth = 64;

	// Сжатый JSON не может разворачиваться бесконечно: верхняя оценка нужна, чтобы
	// зарезервировать байты ДО развёртки. Реальные кадры жмутся на 5-15×, но
	// синтетические/однообразные данные (например, Base64 из нулей в protocoltest)
	// дают гораздо больше; 1024× + 256КиБ не ломают их и всё равно ограничивают бомбу.
	internal const int InboundJsonCompressionRatioCap = 1024;

	internal const int InboundJsonCompressionSlack = 256 * 1024;

	private const int InboxMaxMessages = 65536;

	private const long InboxMaxBytes = 64L * 1024 * 1024;

	internal const int InboxPeerMaxMessages = 4096;

	internal const long InboxPeerMaxBytes = 8L * 1024 * 1024;

	internal const double InboundBurstMessages = 256;

	private const double InboundMessagesPerSecond = 128;

	internal const double InboundBurstBytes = 8L * 1024 * 1024;

	private const double InboundBytesPerSecond = 2L * 1024 * 1024;

	private const double InboundDropLogSeconds = 1.0;

	// Реконнект не должен давать свежий burst: bucket живёт по личности (IP до
	// аутентификации, SteamId после), а не по peerKey. Idle-TTL косметический:
	// за 600 с любой bucket и так полностью восполняется, удаляется только память.
	private const double InboundBucketIdleSeconds = 600.0;

	private const double InboundBucketSweepSeconds = 60.0;

	private static object InboundBudgetGate => SharedState.Gate("VTMP.InboundBudget.Gate");

	private static ConcurrentDictionary<int, long[]> InboxAccounts =>
		GetShared("VTMP.InboundBudget.InboxAccounts", () => new ConcurrentDictionary<int, long[]>());

	private static long[] InboxGlobalAccount =>
		GetShared("VTMP.InboundBudget.InboxGlobal", () => new long[2]);

	private const string KeyParkOverflow = "VTMP.Inbound.ParkOverflow";

	private const string KeyParkBudgetDrop = "VTMP.Inbound.ParkBudgetDrop";

	private const string KeyParkHandoff = "VTMP.Inbound.ParkHandoff";

	public static int ParkOverflowCount => SharedState.Get<int>(KeyParkOverflow);

	public static int ParkBudgetDropCount => SharedState.Get<int>(KeyParkBudgetDrop);

	public static int ParkHandoffCount => SharedState.Get<int>(KeyParkHandoff);

	internal static void NoteParkOverflow(int count = 1)
	{
		SharedState.Set(KeyParkOverflow, ParkOverflowCount + count);
	}

	internal static void NoteParkBudgetDrop()
	{
		SharedState.Set(KeyParkBudgetDrop, ParkBudgetDropCount + 1);
	}

	internal static void NoteParkHandoff(int count)
	{
		SharedState.Set(KeyParkHandoff, ParkHandoffCount + count);
	}

	private static ConcurrentDictionary<string, double[]> InboundRateBuckets =>
		GetShared("VTMP.InboundBudget.RateBuckets", () => new ConcurrentDictionary<string, double[]>());

	private static double[] InboundSweepState =>
		GetShared("VTMP.InboundBudget.RateSweep", () => new double[1]);

	private static ConcurrentQueue<string> InboxQueue =>
		GetShared(KeyInbox, () => new ConcurrentQueue<string>());

	private static double NowSeconds()
	{
		return Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
	}

	private static long InboxRawCost(string raw)
	{
		// Строка в .NET занимает UTF-16; плюс небольшой заголовок объекта.
		return (long)raw.Length * 2L + 24L;
	}

	internal static long RetainedJsonCost(string json)
	{
		return json == null ? 0L : (long)json.Length * 2L + 24L;
	}

	private static int InboxPeerKeyOf(string raw)
	{
		string copy = raw;
		int generation = ParseGenerationAndPeerTag(ref copy, out int peerKey);
		return generation >= 0 ? peerKey : 0;
	}

	// Единственный путь постановки нового сетевого JSON в Inbox.
	public static bool TryEnqueueInbox(int generation, int peerKey, string json)
	{
		string raw = generation + "|" + peerKey + "|" + (json ?? "");
		return TryEnqueueInboxRaw(raw, peerKey);
	}

	private static bool TryEnqueueInboxRaw(string raw, int peerKey)
	{
		if (!TryAccountInboxRaw(raw, peerKey))
		{
			return false;
		}
		InboxQueue.Enqueue(raw);
		return true;
	}

	private static bool TryAccountInboxRaw(string raw, int peerKey)
	{
		long bytes = InboxRawCost(raw);
		lock (InboundBudgetGate)
		{
			long[] global = InboxGlobalAccount;
			if (global[0] + bytes > InboxMaxBytes || global[1] + 1 > InboxMaxMessages)
			{
				return false;
			}
			long[] account = null;
			if (peerKey != 0)
			{
				if (!InboxAccounts.TryGetValue(peerKey, out account))
				{
					account = InboxAccounts.GetOrAdd(peerKey, _ => new long[2]);
				}
				if (account[0] + bytes > InboxPeerMaxBytes || account[1] + 1 > InboxPeerMaxMessages)
				{
					return false;
				}
			}
			global[0] += bytes;
			global[1]++;
			if (account != null)
			{
				account[0] += bytes;
				account[1]++;
			}
			return true;
		}
	}

	// Сообщение уже учтено (перенесено из Inbox в парковку или обратно) — не считать дважды.
	internal static void EnqueueInboxAccounted(string raw)
	{
		InboxQueue.Enqueue(raw);
	}

	// Для SaveSync.Pump: сообщение вынуто из Inbox с сохранением учёта и кладётся в _parked.
	internal static bool TryChargeInboxAccounted(string raw)
	{
		return TryAccountInboxRaw(raw, InboxPeerKeyOf(raw));
	}

	private static void ReleaseInboxFrame(string raw)
	{
		int peerKey = InboxPeerKeyOf(raw);
		long bytes = InboxRawCost(raw);
		lock (InboundBudgetGate)
		{
			long[] global = InboxGlobalAccount;
			global[0] = Math.Max(0, global[0] - bytes);
			global[1] = Math.Max(0, global[1] - 1);
			if (peerKey != 0 && InboxAccounts.TryGetValue(peerKey, out long[] account))
			{
				account[0] = Math.Max(0, account[0] - bytes);
				account[1] = Math.Max(0, account[1] - 1);
				if (account[0] == 0 && account[1] == 0)
				{
					InboxAccounts.TryRemove(peerKey, out _);
				}
			}
		}
	}

	// Обычное потребление главным потоком: снять учёт.
	public static bool TryDequeueInbox(out string raw)
	{
		if (!InboxQueue.TryDequeue(out raw))
		{
			return false;
		}
		ReleaseInboxFrame(raw);
		return true;
	}

	// Для передачи владения Inbox → ParkedHead: сообщение остаётся учтённым до финального TryDequeueParkedHead.
	internal static bool TryDequeueInboxKeepBudget(out string raw)
	{
		return InboxQueue.TryDequeue(out raw);
	}

	public static bool TryDequeueParkedHead(out string raw)
	{
		if (!ParkedHead.TryDequeue(out raw))
		{
			return false;
		}
		ReleaseInboxFrame(raw);
		return true;
	}

	// Хост: единый per-peer token bucket на ВСЕ входящие кадры гостей (JSON и бинарные).
	// peerKey == 0 — это хост/широковещательный поток на клиенте; его не ограничиваем,
	// чтобы не ломать легитимные снимки и синхронизацию.
	internal static bool TryConsumeInboundFrame(int peerKey, long bytes)
	{
		return TryConsumeInboundTokens(peerKey, bytes, consumeMessage: true);
	}

	// Доплата байт после развёртки сжатого кадра: сообщение уже проведено через bucket,
	// поэтому второй раз списывать message-token нельзя.
	internal static bool TryConsumeInboundFrameBytes(int peerKey, long bytes)
	{
		return TryConsumeInboundTokens(peerKey, bytes, consumeMessage: false);
	}

	private static bool TryConsumeInboundTokens(int peerKey, long bytes, bool consumeMessage)
	{
		if (peerKey == 0)
		{
			return true;
		}
		string identity = InboundIdentityOf(peerKey);
		double now = NowSeconds();
		lock (InboundBudgetGate)
		{
			SweepInboundBuckets(now);
			double[] bucket = InboundRateBuckets.GetOrAdd(identity, _ =>
				new[] { InboundBurstMessages, InboundBurstBytes, now, 0.0, now });
			double elapsed = now - bucket[2];
			if (elapsed > 0.0)
			{
				bucket[0] = Math.Min(InboundBurstMessages, bucket[0] + elapsed * InboundMessagesPerSecond);
				bucket[1] = Math.Min(InboundBurstBytes, bucket[1] + elapsed * InboundBytesPerSecond);
				bucket[2] = now;
			}
			bucket[4] = now;
			bool allowed = bucket[1] >= bytes && (!consumeMessage || bucket[0] >= 1.0);
			// Нарушение лимита тоже стоит токенов: иначе кадры больше burst можно слать
			// вечно, каждый раз не списывая ни байта. Долг восстанавливается refill-ом.
			if (consumeMessage)
			{
				bucket[0] -= 1.0;
			}
			bucket[1] -= bytes;
			if (!allowed && now - bucket[3] >= InboundDropLogSeconds)
			{
				bucket[3] = now;
				MpLog.Info($"INBOUND-DROP peer={peerKey} who={identity} bytes={bytes} msgTokens={bucket[0]:0} byteTokens={bucket[1]:0}");
			}
			return allowed;
		}
	}

	private static string InboundIdentityOf(int peerKey)
	{
		ulong steamId = PeerSteamIdOf(peerKey);
		if (steamId == 0)
		{
			// TCP после проверенного Steam-тикета: привязка не ставит PeerSteamIds,
			// но именно этот SteamId подтверждён транспортом/тикетом.
			steamId = SteamIdentityRegistry.SteamIdOf(peerKey);
		}
		if (steamId != 0)
		{
			return "s" + steamId.ToString(CultureInfo.InvariantCulture);
		}
		string address = PeerTcpAddressOf(peerKey);
		if (!string.IsNullOrEmpty(address))
		{
			if (IPAddress.TryParse(address, out IPAddress parsed) && parsed.IsIPv4MappedToIPv6)
			{
				address = parsed.MapToIPv4().ToString();
			}
			return "i" + address;
		}
		return "p" + peerKey.ToString(CultureInfo.InvariantCulture);
	}

	private static void SweepInboundBuckets(double now)
	{
		double[] state = InboundSweepState;
		if (now < state[0])
		{
			return;
		}
		state[0] = now + InboundBucketSweepSeconds;
		List<string> idle = null;
		foreach (var pair in InboundRateBuckets)
		{
			if (now - pair.Value[4] >= InboundBucketIdleSeconds)
			{
				(idle ??= new List<string>()).Add(pair.Key);
			}
		}
		if (idle != null)
		{
			for (int i = 0; i < idle.Count; i++)
			{
				InboundRateBuckets.TryRemove(idle[i], out _);
			}
		}
	}

	internal static void SweepInboundBucketsAt(double now)
	{
		lock (InboundBudgetGate)
		{
			SweepInboundBuckets(now);
		}
	}

	// Вызывается после очистки очередей в Stop/Reset; сами очереди не дренирует.
	public static void ResetInboundBudgets()
	{
		lock (InboundBudgetGate)
		{
			InboxAccounts.Clear();
			long[] global = InboxGlobalAccount;
			global[0] = 0;
			global[1] = 0;
			InboundRateBuckets.Clear();
			InboundSweepState[0] = 0.0;
			SharedState.Set(KeyParkOverflow, 0);
			SharedState.Set(KeyParkBudgetDrop, 0);
			SharedState.Set(KeyParkHandoff, 0);
		}
	}
}
