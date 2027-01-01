using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Sockets;

namespace VoxelTycoonMP.Net;

// Ядро сессии: константы/ключи AppDomain-состояния, свойства роли, общие очереди и словари пиров, генерация сессии.
public partial class NetSession
{
	public static class OpResultCodes
	{
		public const int Ok = 0;

		public const int Rejected = 1;

		public const int StaleVersion = 2;

		public const int NoStream = 3;

		public const int ContentMismatch = 4;

		public const int DeferredExpired = 5;

		public const int NeedsRefresh = 6;
	}

	// голова парковки pump — главный поток дочитывает её РАНЬШЕ Inbox.
	// Прежде pump возвращал придержанные сообщения в ХВОСТ Inbox (перестановки
	// при любом бэклоге — заказ ORDERED_WORLD_LANE_DESIGN)
	//
	// Слот AppDomain, а не обычный static: парковку наполняет pump-по��ок SaveSync той
	// копии сборки, которая качает сейв (при клиентском входе это копия меню — см.
	// MainMenuEntry.EnsureClientInfrastructure), а читает ModEntry.PumpInbox уже копия
	// мира. Обычный static давал две разные очереди: сообщения, пришедшие во время
	// скачивания, оставались в очереди меню-копии навсегда.
	public static ConcurrentQueue<string> ParkedHead => GetShared(KeyParkedHead, () => new ConcurrentQueue<string>());

	// клиентские метрики порядка (ORDER HEALTH)
	// метрики порядка World-кадров одной сетевой игры
	private sealed class OrderState
	{
		public long GapCount;

		public long WorldFramesSeen;

		public long SkippedByBoundary;

		public long LastWorldSeqSeen;
	}

	private static readonly SessionData<OrderState> Order = new();

	// Только метрика порядка; фильтр границы сейва (WorldSeq <= SkipWorldSeqUpTo)
	// делает вызывающий — ему нужен ещё модовый IsServiceWorldType.
	public static void NoteWorldFrameClient(long wlSeq)
	{
		if (wlSeq != 0)
		{
			var order = Order.Current;
			if (wlSeq <= order.LastWorldSeqSeen && order.LastWorldSeqSeen != 0)
			{
				System.Threading.Interlocked.Increment(ref order.GapCount);
				MpLog.Error($"ORDER-GAP: WLSeq {wlSeq} <= последнего {order.LastWorldSeqSeen} — регресс транспорта/полос");
			}
			order.LastWorldSeqSeen = wlSeq;
			System.Threading.Interlocked.Increment(ref order.WorldFramesSeen);
		}
	}

	public static void NoteBoundarySkip()
	{
		System.Threading.Interlocked.Increment(ref Order.Current.SkippedByBoundary);
	}

	public static string DescribeOrderHealth()
	{
		var order = Order.Current;
		return $"world={order.WorldFramesSeen} gaps={order.GapCount} boundarySkipped={order.SkippedByBoundary} lastWL={order.LastWorldSeqSeen}";
	}

	// граница сейва — World-кадры с WorldSeq <= S уже в сейве.
	//
	// Слот AppDomain: границу ставит pump-поток SaveSync копии, которая качает сейв
	// (при клиентском входе — копия меню), а читает главный поток мира. Обычный
	// static long давал мир-копии всегда 0, то есть фильтр «кадры уже в сейве» на
	// клиенте не срабатывал ни разу. Чтение/запись — через слот с барьером: long
	// без него не только теряет видимость, но и неатомарен на 32-бит (рваное
	// значение = ложная граница).
	private static readonly string KeySkipWorldSeqUpTo = "VTMP.SkipWorldSeqUpTo";

	public static long SkipWorldSeqUpTo
	{
		get
		{
			// Значение лежит в boxed long. Отдельный барьер не нужен: обращение к слоту
			// идёт через AppDomain.GetData, который синхронизирован изнутри, поэтому
			// запись pump-потока видна читателю целиком (без «рваного» long на 32-бит).
			SharedState.GetOrCreate(KeySkipWorldSeqUpTo, () => (object)0L);
			return SharedState.Raw(KeySkipWorldSeqUpTo) is long value ? value : 0L;
		}
	}

	public static void SetJoinBoundary(long saveWorldSeq)
	{
		// присваиваем, а не только повышаем: после рестарта хоста на старом сейве
		// в пределах 120с окна клиент с завышенной границей молча пропускал
		// НОВЫЕ кадры до догона seq
		long current = SkipWorldSeqUpTo;
		if (saveWorldSeq != current)
		{
			SharedState.Set(KeySkipWorldSeqUpTo, saveWorldSeq);
			MpLog.Info($"JOIN-BOUNDARY: World-кадры с WorldSeq <= {saveWorldSeq} будут пропущены (уже в сейве)");
		}
	}

	// Новая сессия транспорта к хосту: WLSeq начинает новый домен (хост-процесс
	// штампует с 1), прежний «последний виденный» дал бы ложный ORDER-GAP на
	// первом кадре вернувшегося хоста. Детектор внутри сессии не страдает:
	// сравниваем мы только кадры одной сессии.
	public static void ResetWorldSeqSeen()
	{
		Order.Current.LastWorldSeqSeen = 0;
	}

	// счётчики порядка забываются сами (SessionData); граница сейва лежит в слоте AppDomain
	public static void ResetOrderState()
	{
		SharedState.Set(KeySkipWorldSeqUpTo, 0L);
	}
	private sealed class BufferedFrame
	{
		public byte Kind;

		public byte[] Payload;

		public int[] Recipients;

		// форс низкого приоритета (BroadcastLow): без признака EndOpBuffer→
		// BroadcastRawInternal пересчитал бы приоритет по типу, и не-bulk кадр
		// ушел бы в ВЫСОКУЮ очередь — форс обязан пережить буферизацию
		public bool ForceLow;
	}

	public const int DefaultPort = 25566;

	private static readonly string KeyIsHost = "VTMP.IsHost";

	private static readonly string KeyIsActive = "VTMP.IsActive";

	private static readonly string KeyIsConnected = "VTMP.IsConnected";

	private static readonly string KeyListener = "VTMP.Listener";

	private static readonly string KeyInbox = "VTMP.Inbox";

	private static readonly string KeyStreamInbox = "VTMP.StreamInbox";

	private static readonly string KeyParkedHead = "VTMP.ParkedHead";

	private static readonly string KeyPeersByKey = "VTMP.PeersByKey";

	internal const byte FrameKindPositions = 4;

	private const byte FrameKindPositionsBin = 5;

	private const byte FrameKindCargoBin = 6;

	// бинарный курсор игрока (CursorPacket): в отличие от 4..6 ходит в обе стороны
	private const byte FrameKindCursorBin = 7;

	// JSON-кадр (вид 1), сжатый deflate (FrameCompression): на приёме разворачивается обратно в вид 1
	private const byte FrameKindJsonDeflate = 8;

	public const byte FrameKindSaveChunk = 3;

	public const byte FrameKindJson = 1;

	private const byte FrameKindStream = 2;

	private static readonly string KeyOutboxRunning = "VTMP.Outbox.Running";

	private static readonly string KeyOutboxDropped = "VTMP.Outbox.Dropped";

	private const int ItemQueued = 0;

	private const int ItemSending = 1;

	private const int ItemCancelled = 2;

	private static readonly string KeyPeerOutboxes = "VTMP.Outbox.Peers";

	private const int PeerSlicePerPass = 8;

	private static readonly string KeyFrozenNotified = "VTMP.Net.FrozenNotified";

	private static readonly string KeyLinkLostGen = "VTMP.LinkLostGen";

	private static readonly string KeyPosPendingPerPeer = "VTMP.PositionPending.PerPeer";

	private static readonly string KeySessionGeneration = "VTMP.Net.SessionGeneration";

	private static readonly string KeyGenLock = "VTMP.Generation.Lock";

	public bool IsHost
	{
		get => GetBool(KeyIsHost);
		private set
		{
			SetBool(KeyIsHost, value);
		}
	}

	public bool IsActive
	{
		get => GetBool(KeyIsActive);
		private set
		{
			SetBool(KeyIsActive, value);
		}
	}

	public bool IsConnected
	{
		get => GetBool(KeyIsConnected);
		private set
		{
			SetBool(KeyIsConnected, value);
		}
	}

	public ConcurrentQueue<string> Inbox => GetShared(KeyInbox, () => new ConcurrentQueue<string>());

	public int PeerCount
	{
		get
		{
			if (!IsHost)
			{
				return 0;
			}
			// считаются только соединения после Hello: случайное соединение до Hello
			// показывалось в HUD и диагностике как игрок
			int admitted = 0;
			foreach (var peerObject in PeerObjects)
			{
				if (ReceivesBroadcasts(peerObject.Key))
				{
					admitted++;
				}
			}
			return admitted;
		}
	}

	public ConcurrentQueue<byte[]> StreamInbox => GetShared(KeyStreamInbox, () => new ConcurrentQueue<byte[]>());

	public static ConcurrentDictionary<int, object> PeerObjects =>
		GetShared(KeyPeersByKey, () => new ConcurrentDictionary<int, object>());

	public static ConcurrentDictionary<int, Action<byte, byte[]>> PeerSenders =>
		GetShared("VTMP.PeerSenders", () => new ConcurrentDictionary<int, Action<byte, byte[]>>());

	public static ConcurrentDictionary<int, ulong> PeerSteamIds =>
		GetShared("VTMP.PeerSteamIds", () => new ConcurrentDictionary<int, ulong>());

	// Bulk-канал: ВТОРОЕ SNS-соединение (P2P порт 1) только для чанков сейва (kind=3).
	// Надёжный упорядоченный поток главного соединения не блокируется мегабайтами —
	// контрольные сообщения (пинги/синки) больше не стоят за 500КБ-чанками.
	// value — object[] (общий слот AppDomain, см. SharedState), раскладка — константы Bulk*
	public const int BulkSend = 0;        // Action<byte, byte[]>: отправить кадр

	public const int BulkPoll = 1;        // Action: опросить входящие

	public const int BulkClose = 2;       // Action: закрыть соединение

	public const int BulkConnection = 3;  // само соединение (SteamPeerConnection)

	public static ConcurrentDictionary<int, object[]> BulkChannels =>
		GetShared("VTMP.BulkChannels", () => new ConcurrentDictionary<int, object[]>());

	/// <summary>peerKey по steamId (для маршрутизации bulk-соединений на хосте).</summary>
	public static int PeerKeyOfSteamId(ulong steamId)
	{
		if (steamId == 0)
		{
			return 0;
		}
		foreach (var entry in PeerSteamIds)
		{
			if (entry.Value == steamId)
			{
				return entry.Key;
			}
		}
		return 0;
	}

	private TcpListener Listener
	{
		get => SharedState.Raw(KeyListener) as TcpListener;
		set => SharedState.Set(KeyListener, value);
	}

	public int HostPort { get; private set; }

	public static string LastHostAddress
	{
		get => SharedState.Get<string>("VTMP.LastHost.Address");
		private set
		{
			SharedState.Set("VTMP.LastHost.Address", value);
		}
	}

	public static int LastHostPort
	{
		get => SharedState.Get<int>("VTMP.LastHost.Port");
		private set
		{
			SharedState.Set("VTMP.LastHost.Port", value);
		}
	}

	// Живость пиров: единственная реализация — PeerLivenessMonitor (Transport);
	// его данные лежат в слоте AppDomain, обёртка — своя у каждой копии сборки
	// (полное обоснование слота — комментарий в PeerLivenessMonitor.cs). Таймаут —
	// дефолтные 30с.
	private static readonly PeerLivenessMonitor Liveness = new();

	private static int SessionGeneration
	{
		get => (int)(SharedState.Raw(KeySessionGeneration) ?? 0);
		set => SharedState.Set(KeySessionGeneration, value);
	}

	public static int CurrentGeneration => SessionGeneration;

	private static object GenLock => GetShared(KeyGenLock, () => new object());

	private static bool GetBool(string key)
	{
		return SharedState.Get<bool>(key);
	}

	private static void SetBool(string key, bool value)
	{
		SharedState.Set(key, value);
	}

	internal static T GetShared<T>(string key, Func<T> factory) where T : class
	{
		// SharedLock — static-объект, у каждой копии сборки свой: блокировка не общая;
		// общая только у AppDomain внутри SharedState.GetOrCreate
		return SharedState.GetOrCreate(key, factory);
	}
}
