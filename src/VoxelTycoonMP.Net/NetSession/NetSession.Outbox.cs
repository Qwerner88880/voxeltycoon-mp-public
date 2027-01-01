using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using VoxelTycoonMP.Ui;
using System.Globalization;
using System.IO;
using System.Net.Sockets;

namespace VoxelTycoonMP.Net;

// Отправка: outbox-воркер с паркингом SNS-лимитов, пер-пировыми очередями, op-буфером и ретраями SendReliableWithRetry.
public partial class NetSession
{
	private static long _lastOutboxAgeWarnTicks;

	private static readonly long ParkDeadlineTicks = 1200000000;

	// ThreadStatic — буфер операции виден ТОЛЬКО главному потоку
	// (конвейер); фоновые отправки SaveSync/стрима больше не попадают
	// в буфер и не выбрасываются при отказе чужой операции
	[ThreadStatic]
	private static bool _opBufferActive;

	private static readonly List<BufferedFrame> _opBuffer = new();

	// Лок запуска воркера — объект в общем слоте (как GenLock): static-объект у каждой
	// копии сборки свой, а воркер обязан быть один на процесс. Прежние общие очереди
	// отправки (VTMP.Outbox / VTMP.Outbox.Prio) удалены — рассылка идёт пер-пировыми
	// боксами PeerOutboxes
	private static object OutboxWorkerGate => GetShared("VTMP.Outbox.WorkerGate", () => new object());

	private static int OutboxRunning
	{
		get => SharedState.Get<int>(KeyOutboxRunning);
		set => SharedState.Set(KeyOutboxRunning, value);
	}

	private static long OutboxWorkerEpoch
	{
		get => SharedState.Get<long>("VTMP.Outbox.Epoch");
		set => SharedState.Set("VTMP.Outbox.Epoch", value);
	}

	private static long OutboxDropped
	{
		get => SharedState.Get<long>(KeyOutboxDropped);
		set => SharedState.Set(KeyOutboxDropped, value);
	}

	private static ConcurrentDictionary<int, object[]> PeerOutboxes =>
		GetShared(KeyPeerOutboxes, () => new ConcurrentDictionary<int, object[]>());

	// ── Раскладка ──
	// Кадр и бокс пира — object[] из типов BCL, а не свои классы: очереди лежат в слотах
	// AppDomain и общие для всех копий сборки мода (см. SharedState). Экземпляр своего
	// класса из одной копии сборки другая копия привести к «своему» типу не сможет.
	// Кадр (элемент очереди):
	private const int ItemPeerKey = 0;          // int: кому

	private const int ItemKind = 1;             // byte: вид кадра транспорта (1 = JSON, 4/5 = позиции, 3 = чанк сейва…)

	private const int ItemPayload = 2;          // byte[]: тело; у позиций kind 4 подставляется в момент отправки

	private const int ItemDone = 3;             // ManualResetEventSlim или null: ждёт ли отправитель исхода (blocking)

	private const int ItemError = 4;            // Exception[1]: исход для ждущего отправителя

	private const int ItemContext = 5;          // string: подпись для логов

	private const int ItemGeneration = 6;       // int: поколение сессии при постановке (-1 = не проверять)

	// слот 7 — ЗАРЕЗЕРВИРОВАН, всегда null: прежде cancel-событие, которого никто
	// не ждал (реальная отмена — CAS состояния в ItemTryCancel); слоты не
	// перенумеровывать — раскладку читают все копии сборки
	private const int ItemCancel = 7;

	private const int ItemState = 8;            // int[1]: 0 — в очереди, 1 — отправляется, 2 — отменён отправителем

	private const int ItemEnqueuedTicks = 9;    // long: когда поставлен (UTC ticks)

	private const int ItemPositionSeq = 10;     // long: номер снимка позиций (для отбрасывания устаревших)

	private const int ItemBytes = 11;           // long: учтённый размер кадра (payload + накладные) в бюджете очереди

	private const int ItemLength = 12;

	// Бокс пира (значение PeerOutboxes): [0] и [1] — очереди, см. HighQueueOf / LowQueueOf
	private const int BoxParked = 2;            // Queue<object[]>: кадры, отложенные лимитом отправки

	private const int BoxRetryAtTicks = 3;      // long: не раньше какого момента повторять припаркованное

	private const int BoxRetryCount = 4;        // int: сколько повторов подряд (для растущей паузы)

	private const int BoxParkedSinceTicks = 5;  // long: с какого момента пир в паркинге (0 = не в паркинге)

	private const int BoxCounters = 6;          // long[]: счётчики байт/кадров очередей (см. Counter*)

	private const int BoxLength = 7;

	// VT205-07: пер-пировый бюджет очередей. Медленный/нечитающий гость больше не копит
	// кадры без предела: Low-очередь (снимки, позиции) при переполнении теряет САМЫЙ
	// СТАРЫЙ кадр, High-очередь (World/Control) — сигнал реальной перегрузки, и пир
	// отключается. Байты считаются по кадрам, стоящим в очередях/парке.
	internal const long OutboxMaxBytesPerPeer = 8L * 1024 * 1024;

	internal const int OutboxMaxItemsPerPeer = 8192;

	private const int CounterHighBytes = 0;

	private const int CounterLowBytes = 1;

	private const int CounterParkBytes = 2;

	private const int CounterHighItems = 3;

	private const int CounterLowItems = 4;

	private const int CounterParkItems = 5;

	private const int CounterOverload = 6;

	private const int CounterDropped = 7;

	private const int CounterLength = 8;

	private static long[] BoxCountersOf(object[] peerBox)
	{
		return (long[])peerBox[BoxCounters];
	}

	private static long OutboxItemCost(byte[] payload)
	{
		return (payload?.Length ?? 0) + 64L;
	}

	private static long ObItemBytes(object[] item)
	{
		if (item.Length > ItemBytes && item[ItemBytes] is long stored)
		{
			return stored;
		}
		return OutboxItemCost(ObPayload(item));
	}

	private static void ReleaseOutboxSlot(object[] peerBox, int bytesIndex, int itemsIndex, long cost)
	{
		long[] counters = BoxCountersOf(peerBox);
		Interlocked.Add(ref counters[bytesIndex], -cost);
		Interlocked.Decrement(ref counters[itemsIndex]);
	}

	// Резервирует место в бюджете пира. При переполнении сбрасывает самые старые
	// Low-кадры (снимки переживаемы — придёт следующий). Если места нет и после
	// этого (High-кадр или сам кадр больше потолка) — снимает резерв и возвращает
	// false: вызывающий завершает item ошибкой и рвёт соединение пира.
	private static bool TryReserveOutboxSlot(int peerKey, object[] peerBox, bool hiLane, long cost, out string rejectReason)
	{
		rejectReason = null;
		long[] counters = BoxCountersOf(peerBox);
		int bytesIndex = hiLane ? CounterHighBytes : CounterLowBytes;
		int itemsIndex = hiLane ? CounterHighItems : CounterLowItems;
		Interlocked.Add(ref counters[bytesIndex], cost);
		Interlocked.Increment(ref counters[itemsIndex]);
		long totalBytes;
		long totalItems;
		while (true)
		{
			totalBytes = Interlocked.Read(ref counters[CounterHighBytes]) + Interlocked.Read(ref counters[CounterLowBytes])
				+ Interlocked.Read(ref counters[CounterParkBytes]);
			totalItems = Interlocked.Read(ref counters[CounterHighItems]) + Interlocked.Read(ref counters[CounterLowItems])
				+ Interlocked.Read(ref counters[CounterParkItems]);
			if (totalBytes <= OutboxMaxBytesPerPeer && totalItems <= OutboxMaxItemsPerPeer)
			{
				return true;
			}
			if (LowQueueOf(peerBox).TryDequeue(out object[] oldest))
			{
				Interlocked.Add(ref counters[CounterLowBytes], -ObItemBytes(oldest));
				Interlocked.Decrement(ref counters[CounterLowItems]);
				long dropped = Interlocked.Increment(ref counters[CounterDropped]);
				OutboxDropped++;
				CompleteItem(oldest, new Exception($"outbox overflow (low dropped) ({ObContext(oldest)})"));
				if (dropped <= 3 || dropped % 1000 == 0)
				{
					MpLog.Info($"OUTBOX overflow peer {peerKey}: dropped oldest low frame ({dropped}) "
						+ $"bytes={totalBytes}/{OutboxMaxBytesPerPeer} items={totalItems}/{OutboxMaxItemsPerPeer} ctx={ObContext(oldest)}");
				}
				continue;
			}
			break;
		}
		Interlocked.Add(ref counters[bytesIndex], -cost);
		Interlocked.Decrement(ref counters[itemsIndex]);
		rejectReason = hiLane
			? $"high lane overflow ({totalBytes}B/{totalItems} items, cap {OutboxMaxBytesPerPeer}B/{OutboxMaxItemsPerPeer})"
			: $"frame of {cost}B exceeds peer outbox budget ({totalBytes}/{totalItems})";
		return false;
	}

	// Возвращает true — кадр поставлен в очередь. false — кадр отвергнут переполнением
	// (item уже завершён ошибкой); вызывающий обязан разорвать соединение пира ВНЕ
	// лока очередей (DisconnectPeer дренирует бокс пира).
	private static bool TryEnqueueOutboxItem(int peerKey, object[] peerBox, object[] item, bool hiLane, out string rejectReason)
	{
		long cost = OutboxItemCost(ObPayload(item));
		item[ItemBytes] = cost;
		if (TryReserveOutboxSlot(peerKey, peerBox, hiLane, cost, out rejectReason))
		{
			(hiLane ? HighQueueOf(peerBox) : LowQueueOf(peerBox)).Enqueue(item);
			return true;
		}
		long[] counters = BoxCountersOf(peerBox);
		bool alreadyOverloaded = Interlocked.Exchange(ref counters[CounterOverload], 1L) == 1L;
		long dropped = Interlocked.Increment(ref counters[CounterDropped]);
		OutboxDropped++;
		if (!alreadyOverloaded)
		{
			MpLog.Info($"OUTBOX overflow peer {peerKey}: {rejectReason} ctx={ObContext(item)} ({dropped} dropped)");
		}
		CompleteItem(item, new Exception(rejectReason));
		return false;
	}

	// приоритетная очередь пира: полосы Control и World
	private static ConcurrentQueue<object[]> HighQueueOf(object[] peerBox)
	{
		return (ConcurrentQueue<object[]>)peerBox[0];
	}

	// низкая очередь пира: полосы Snapshot и Ephemeral, с квотой справедливости
	private static ConcurrentQueue<object[]> LowQueueOf(object[] peerBox)
	{
		return (ConcurrentQueue<object[]>)peerBox[1];
	}

	private static byte ObKind(object[] item)
	{
		return (byte)item[ItemKind];
	}

	private static byte[] ObPayload(object[] item)
	{
		return (byte[])item[ItemPayload];
	}

	private static ManualResetEventSlim ObDone(object[] item)
	{
		return (ManualResetEventSlim)item[ItemDone];
	}

	private static Exception[] ObErr(object[] item)
	{
		return (Exception[])item[ItemError];
	}

	private static string ObContext(object[] item)
	{
		return (string)item[ItemContext];
	}

	public static void SendReliableWithRetry(int peerKey, byte kind, byte[] payload, bool blocking = false, string context = null,
		int expectedGeneration = -1, bool priority = false, long positionSeq = 0)
	{
		if (expectedGeneration >= 0 && CurrentGeneration != expectedGeneration)
		{
			MpLog.Dbg($"SendReliableWithRetry: stale generation {expectedGeneration}, dropping {context ?? "?"}");
			if (blocking)
			{
				throw new Exception($"dropped: stale generation {expectedGeneration} ({context ?? "?"})");
			}
			return;
		}
		if (!PeerSenders.ContainsKey(peerKey))
		{
			if (blocking)
			{
				throw new Exception($"peer {peerKey} gone before enqueue ({context ?? "?"})");
			}
			return;
		}
		// порядок элементов = константы Item* (см. «Раскладка» выше)
		object[] outboxItem = new object[ItemLength]
		{
			peerKey,
			kind,
			payload,
			blocking ? new ManualResetEventSlim(initialState: false) : null,
			new Exception[1],
			context ?? "",
			expectedGeneration,
			null, // ItemCancel: слот зарезервирован, отмена идёт CAS ItemTryCancel
			new int[1],
			DateTime.UtcNow.Ticks,
			positionSeq,
			0L
		};
		object[] peerOutbox = GetPeerOutbox(peerKey);
		// полосы. Kind 1 (JSON) классифицируется по типу: World/Control —
		// приоритетная очередь (строгий порядок World — очередью+FIFO), Snapshot/
		// Ephemeral — низкая с квотой справедливости. priority уважается только
		// для не-JSON кадров (бинарные потоки kind 2-6 как раньше)
		bool hiQueue = priority;
		bool enqueued = false;
		bool rejected = false;
		string rejectReason = null;
		if (kind == FrameKindJson)
		{
			var laneType = ExtractTypeSafe(payload);
			if (MessageClassification.IsWorldLane(laneType))
			{
				hiQueue = true;
				// штамп — ТОЛЬКО ХОСТ: клиентские команды World (TrackBuild/
				// Demolish/сигналы/провода) уходят хосту без WLSeq, хост перештампует
				// при бродкасте: чужой номер из клиентского счётчика даёт ложные
				// ORDER-GAP и мнимые разрывы в ORDER HEALTH
				if (MpSettings.Data.OrderedLanes && IsHostSession)
				{
					// штамп+постановка АТОМАРНО: инкремент и enqueue
					// из разных потоков чередовались (seq 6 вставал раньше 5 — ложный
					// ORDER-GAP). Порядок World-очереди задаётся только здесь
					lock (WorldStampGate)
					{
						StampWorldSeq(payload, outboxItem);
						enqueued = TryEnqueueOutboxItem(peerKey, peerOutbox, outboxItem, hiLane: true, out rejectReason);
						rejected = !enqueued;
					}
				}
			}
			else if (MpSettings.Data.OrderedLanes && MessageClassification.LaneOf(laneType) != MsgLane.Control)
			{
				hiQueue = false;
			}
		}
		if (!enqueued && !rejected)
		{
			enqueued = TryEnqueueOutboxItem(peerKey, peerOutbox, outboxItem, hiLane: hiQueue, out rejectReason);
			rejected = !enqueued;
		}
		if (rejected)
		{
			// Переполнение бюджета пира: кадр уже завершён ошибкой (blocking-отправитель
			// получит её ниже). Рвём соединение ВНЕ WorldStampGate — DisconnectPeer
			// дренирует бокс пира.
			DisconnectPeer(peerKey, $"outbox overflow: {rejectReason}");
		}
		else
		{
			NoteTxBytes(kind, (payload?.Length ?? 0) + 9);
			EnsureOutboxWorker();
		}
		if (!blocking)
		{
			return;
		}
		if (!ObDone(outboxItem).Wait(130000))
		{
			if (ItemTryCancel(outboxItem))
			{
				throw new Exception($"outbox wait timeout (130s), item cancelled - NOT sent: {context ?? "?"}");
			}
			// 130с уже сверхщедрые для одного элемента; грейс отправки-в-полёте — 10с
			// (раньше недокументированные 120с давали до ~250с блокировки игрового потока).
			// Исход, пришедший в грейс-окне, честный — разбор ниже общий (null = доставлено):
			// прежний код игнорировал результат Wait и успевшую в грейсе отправку
			// репортил UNKNOWN — SaveSync рвал уже доставленную передачу
			if (!ObDone(outboxItem).Wait(10000))
			{
				throw new Exception($"outbox wait timeout (130s + 10s send-in-flight grace, outcome UNKNOWN): {context ?? "?"}");
			}
		}
		if (ObErr(outboxItem)[0] == null)
		{
			return;
		}
		throw ObErr(outboxItem)[0];
	}

	private static int[] ObState(object[] item)
	{
		if (item.Length <= ItemState)
		{
			return null;
		}
		return item[ItemState] as int[];
	}

	private static long ObEnqueuedTicks(object[] item)
	{
		if (item.Length > ItemEnqueuedTicks)
		{
			object rawTicks = item[ItemEnqueuedTicks];
			if (rawTicks is long)
			{
				return (long)rawTicks;
			}
		}
		return 0;
	}

	private static long ObPositionSeq(object[] item)
	{
		if (item.Length > ItemPositionSeq)
		{
			object slot = item[ItemPositionSeq];
			if (slot is long)
			{
				return (long)slot;
			}
		}
		return 0;
	}

	public static string DescribeOutboxHealth()
	{
		try
		{
			int peerCount = 0;
			int queuedItemCount = 0;
			int parkedItemCount = 0;
			long maxAgeMs = 0;
			long queuedBytes = 0;
			long ticks = DateTime.UtcNow.Ticks;
			var peerOutboxes = PeerOutboxes.ToArray();
			foreach (var outbox in peerOutboxes)
			{
				peerCount++;
				object[] box = outbox.Value;
				long[] counters = box.Length > BoxCounters ? box[BoxCounters] as long[] : null;
				if (counters != null)
				{
					queuedBytes += Interlocked.Read(ref counters[CounterHighBytes])
						+ Interlocked.Read(ref counters[CounterLowBytes])
						+ Interlocked.Read(ref counters[CounterParkBytes]);
				}
				// парк-очередь — BCL Queue<object[]>: воркер мутирует её под lock(peerBox)
				// (Enqueue/Dequeue/ClearPark), перечисление без лока кидало
				// InvalidOperationException и ронило весь отчёт в null
				lock (box)
				{
					var parkQueue = ParkQueueOf(box);
					if (parkQueue != null)
					{
						foreach (object[] parked in parkQueue)
						{
							queuedItemCount++;
							parkedItemCount++;
							NoteAge(parked, ref maxAgeMs);
						}
					}
				}
				foreach (object[] outboxItem in HighQueueOf(box))
				{
					queuedItemCount++;
					NoteAge(outboxItem, ref maxAgeMs);
				}
				foreach (object[] queuedItem in LowQueueOf(box))
				{
					queuedItemCount++;
					NoteAge(queuedItem, ref maxAgeMs);
				}
			}
			return $"peers:{peerCount}/items:{queuedItemCount}/parked:{parkedItemCount}/bytes:{queuedBytes}/maxAge:{maxAgeMs}ms";
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("NetSession.DescribeOutboxHealth", swallowed);
			return null;
		}
	}

	private static void NoteAge(object[] item, ref long maxAgeMs)
	{
		long enqueuedTicks = ObEnqueuedTicks(item);
		if (enqueuedTicks > 0)
		{
			double ageMs = (DateTime.UtcNow.Ticks - enqueuedTicks) / 10000.0;
			if (ageMs > maxAgeMs)
			{
				maxAgeMs = (long)ageMs;
			}
		}
	}

	// счётчик полосы World — глобальный (порядок хоста), назначается при
	// постановке кадра в очередь. Broadcast делит одни байты между пирами —
	// один WLSeq корректен для всех. Retry-кадр с уже проштампованным
	// WLSeq не перештамповывается
	private static long _worldLaneSeq;

	/// <summary> сериализация «инкремент WLSeq + постановка в
	/// World-очередь»: без лока два потока могли вставить кадры в обратном порядке seq.</summary>
	private static readonly object WorldStampGate = new();

	private static void StampWorldSeq(byte[] payload, object[] item)
	{
		try
		{
			string json = Encoding.UTF8.GetString(payload);
			// ВСЕГДА перезаписываем — входящий клиентский кадр с чужим WLSeq
			// (прежде клиент мог штамповать) или relay без штампа получает
			// хостовой номер
			long seq = Interlocked.Increment(ref _worldLaneSeq);
			string stamp = seq.ToString(CultureInfo.InvariantCulture);
			// первое вхождение — поле верхнего уровня: в экранированном строковом
			// значении литерал встретиться не может (кавычки иглы экранируются),
			// а само поле объявлено в NetMessage раньше всех вложенных DTO — тот же
			// класс инварианта, что «Type обязан оставаться ПЕРВЫМ» (NetMessage.cs)
			int wlPos = json.IndexOf("\"WLSeq\":", StringComparison.Ordinal);
			bool stamped = false;
			if (wlPos >= 0)
			{
				int valStart = wlPos + 8;
				int valEnd = json.IndexOf(',', valStart);
				if (valEnd < 0 || valEnd > json.IndexOf('}', valStart))
				{
					valEnd = json.IndexOf('}', valStart);
				}
				if (valEnd > valStart)
				{
					json = json.Substring(0, valStart) + stamp + json.Substring(valEnd);
					stamped = true;
				}
			}
			if (!stamped && wlPos < 0)
			{
				// поля не было вовсе (обычный путь хоста — клиентские кадры World
				// уходят без штампа) — вставка перед закрывающей скобкой
				int close = json.LastIndexOf('}');
				if (close > 0 && json[close - 1] != '{')
				{
					json = $"{json.Substring(0, close)},\"WLSeq\":{stamp}{json.Substring(close)}";
					stamped = true;
				}
			}
			if (stamped)
			{
				item[ItemPayload] = Encoding.UTF8.GetBytes(json);
				return;
			}
			// нештампованный кадр НЕ дропаем: WLSeq=0 => клиент пропустит лишь
			// проверку порядка (NetMessage.WLSeq) — но молчаливая слепота детектора
			// ORDER-GAP недопустима, отказ видимый. Сюда попадает только сломанный
			// JSON (значение не разобрать / нет '}') — дубликат ключа его не спасёт,
			// читатель падает на первом же вхождении
			MpLog.Error($"StampWorldSeq: некуда поставить WLSeq {stamp} — ORDER-GAP на клиенте не проверится");
		}
		catch (Exception ex)
		{
			MpLog.Error($"StampWorldSeq: {ex.Message} — кадр уйдёт без WLSeq, ORDER-GAP на клиенте не проверится");
		}
	}

	private static bool IsHostSession
	{
		get
		{
			try
			{
				return SharedState.Get<bool>(KeyIsHost);
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("NetSession.IsHostSession", swallowed);
				return false;
			}
		}
	}

	// Тип из БАЙТ кадра без GetString всего тела: классификация полосы в
	// SendReliableWithRetry зовётся на каждый кадр (в broadcast — на каждого
	// пира), и GetString аллоцировал полную копию тела (500КБ SaveChunk — ради
	// первых байт). Игла "Type": — чистый ASCII, UTF-8 прозрачен для ASCII-иглы
	// (мультибайтовые последовательности не дают байтов < 0x80), а Type — ПЕРВОЕ
	// поле NetMessage: первое вхождение байтов = первому вхождению в тексте,
	// где парсил ExtractType (в экранированном строковом значении литерал
	// не встретится — закрывающая кавычка иглы экранируется бэкслешем)
	private static MsgType ExtractTypeSafe(byte[] payload)
	{
		try
		{
			if (payload == null || payload.Length < 7)
			{
				return (MsgType)(-1);
			}
			int limit = payload.Length - 7;
			for (int i = 0; i <= limit; i++)
			{
				if (payload[i] != (byte)'"' || payload[i + 1] != (byte)'T' || payload[i + 2] != (byte)'y'
					|| payload[i + 3] != (byte)'p' || payload[i + 4] != (byte)'e' || payload[i + 5] != (byte)'"'
					|| payload[i + 6] != (byte)':')
				{
					continue;
				}
				// цифры сразу после двоеточия — ровно как ExtractType (компактный
				// JSON без пробелов); >int.MaxValue переполнял int.Parse и через
				// catch возвращал -1 — здесь то же, без исключения
				int pos = i + 7;
				int digitsStart = pos;
				long value = 0;
				for (; pos < payload.Length && payload[pos] >= (byte)'0' && payload[pos] <= (byte)'9'; pos++)
				{
					value = value * 10 + (payload[pos] - (byte)'0');
					if (value > int.MaxValue)
					{
						return (MsgType)(-1);
					}
				}
				if (pos == digitsStart)
				{
					return (MsgType)(-1);
				}
				return (MsgType)value;
			}
			return (MsgType)(-1);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("NetSession.ExtractTypeSafe", swallowed);
			return (MsgType)(-1);
		}
	}

	private static object[] GetPeerOutbox(int peerKey)
	{
		// [2] — ОЧЕРЕДЬ припаркованных SNS-лимитом кадров (был единственный слот:
		// второй подряд лимит молча затирал первый кадр без CompleteItem —
		// неблокирующий отправитель терял его бесследно, блокирующий узнавал
		// лишь через 130с «outcome UNKNOWN»
		// порядок элементов = константы Box* (см. «Раскладка» выше)
		return PeerOutboxes.GetOrAdd(peerKey, (p0) => new object[BoxLength]
		{
			new ConcurrentQueue<object[]>(),
			new ConcurrentQueue<object[]>(),
			new Queue<object[]>(),
			0L,
			0,
			0L,
			new long[CounterLength]
		});
	}

	// верхняя граница паркинга на пира: защищает память при шторме лимитов;
	// старейший переполнения завершается ошибкой (отправитель честно узнаёт)
	private const int ParkQueueCapacity = 64;

	private static Queue<object[]> ParkQueueOf(object[] peerBox)
	{
		return peerBox[BoxParked] as Queue<object[]>;
	}

	private static bool TakeNextPeerItem(object[] peerBox, out object[] item, out bool wasParked)
	{
		// ПАРК ПЕРЕД ПРИОРИТЕТНОЙ ОЧЕРЕДЬЮ: запаркованный кадр
		// всегда СТАРШЕ всего стоящего в очередях — после backoff он обязан уйти
		// первым, иначе младший World-кадр обгонял старший (инверсия WLSeq — ровно
		// то, что полосы исключают). Урок B2/5 цел: контроль ждёт не 120с, а длину
		// парка (единицы кадров) — голодание было у парка-СЛОТА, теперь очередь
		// с дедлайном на уровне пира (BoxRetryAtTicks).
		wasParked = false;
		lock (peerBox)
		{
			// FIFO паркинга: голова повторяет отправку по истечении backoff (BoxRetryAtTicks)
			var queue = ParkQueueOf(peerBox);
			if (queue != null && queue.Count > 0)
			{
				item = queue.Dequeue();
				ReleaseOutboxSlot(peerBox, CounterParkBytes, CounterParkItems, ObItemBytes(item));
				wasParked = true;
				return true;
			}
		}
		if (HighQueueOf(peerBox).TryDequeue(out item))
		{
			ReleaseOutboxSlot(peerBox, CounterHighBytes, CounterHighItems, ObItemBytes(item));
			return true;
		}
		if (LowQueueOf(peerBox).TryDequeue(out item))
		{
			ReleaseOutboxSlot(peerBox, CounterLowBytes, CounterLowItems, ObItemBytes(item));
			return true;
		}
		return false;
	}

	private static bool TakeNextLowItem(object[] peerBox, out object[] item)
	{
		if (LowQueueOf(peerBox).TryDequeue(out item))
		{
			ReleaseOutboxSlot(peerBox, CounterLowBytes, CounterLowItems, ObItemBytes(item));
			return true;
		}
		return false;
	}

	private static void ClearPark(object[] peerBox, object[] item)
	{
		lock (peerBox)
		{
			var queue = ParkQueueOf(peerBox);
			if (queue != null && queue.Count > 0)
			{
				// Queue<T> не умеет точечное удаление: перестраиваем без item
				// (паркинг обычно 0-2 кадра — копия копеечная)
				var retainedParkedItems = new Queue<object[]>(queue.Count);
				bool removed = false;
				foreach (object[] parked in queue)
				{
					if (!removed && parked == item)
					{
						removed = true;
						ReleaseOutboxSlot(peerBox, CounterParkBytes, CounterParkItems, ObItemBytes(parked));
						continue;
					}
					retainedParkedItems.Enqueue(parked);
				}
				peerBox[BoxParked] = retainedParkedItems;
				if (removed && retainedParkedItems.Count == 0)
				{
					peerBox[BoxParkedSinceTicks] = 0;
				}
				return;
			}
			peerBox[BoxParkedSinceTicks] = 0;
		}
	}

	internal static bool ItemTryStartSending(object[] item)
	{
		int[] obState = ObState(item);
		if (obState != null)
		{
			return Interlocked.CompareExchange(ref obState[0], ItemSending, ItemQueued) == ItemQueued;
		}
		return false;
	}

	internal static bool ItemTryCancel(object[] item)
	{
		int[] obState = ObState(item);
		if (obState != null)
		{
			return Interlocked.CompareExchange(ref obState[0], ItemCancelled, ItemQueued) == ItemQueued;
		}
		return false;
	}

	private static int ObGen(object[] item)
	{
		if (item.Length <= ItemGeneration)
		{
			return -1;
		}
		return (int)item[ItemGeneration];
	}

	private static void EnsureOutboxWorker()
	{
		lock (OutboxWorkerGate)
		{
			if (OutboxRunning == 0)
			{
				OutboxRunning = 1;
				OutboxWorkerEpoch++;
				var worker = new Thread(OutboxWorkerLoop)
				{
					IsBackground = true,
					Name = "VTMP-Outbox"
				};
				worker.Start(OutboxWorkerEpoch);
			}
		}
	}

	private static void OutboxWorkerLoop(object state)
	{
		long workerEpoch = (long)state;
		while (OutboxRunning == 1 && OutboxWorkerEpoch == workerEpoch)
		{
			try
			{
				if (!ProcessOutboxPass())
				{
					Thread.Sleep(1);
				}
			}
			catch (Exception ex)
			{
				// Верхний гард воркера: EnsureOutboxWorker поднимает поток только при
				// OutboxRunning == 0, поэтому исключение, пережившее локальные catch
				// прохода (например, незавёрнутые вызовы DisconnectPeer из catch
				// SendPeerItem), убивало воркер навсегда — вся исходящая рассылка
				// замирала молча до конца сессии. Кадры остаются в очередях и уходят
				// следующим проходом; пауза — чтобы устойчивый сбой не грел цикл логов
				MpLog.Error($"OUTBOX worker pass failed: {ex.GetType().Name}: {ex.Message}");
				Thread.Sleep(100);
			}
		}
	}

	private static bool ProcessOutboxPass()
	{
		var peerOutboxes = PeerOutboxes.ToArray();
		if (peerOutboxes.Length == 0)
		{
			return false;
		}
		long ticks = DateTime.UtcNow.Ticks;
		bool didWork = false;
		var outboxesToProcess = peerOutboxes;
		for (int i = 0; i < outboxesToProcess.Length; i++)
		{
			var outbox = outboxesToProcess[i];
			object[] box = outbox.Value;
			long nextSendTicks = (box[BoxRetryAtTicks] is long storedTicks) ? storedTicks : 0;
			if (ticks < nextSendTicks)
			{
				continue;
			}
			for (int j = 0; j < PeerSlicePerPass; j++)
			{
				// квота — после 8 отправок приоритетных кадров (World+Control)
				// выпускаем один кадр низкой очереди, если она не пуста (урок B2/5
				// наоборот: снимки не должны голодать при шторме построек)
				if (j == PeerSlicePerPass - 1 && !LowQueueOf(box).IsEmpty && TakeNextLowItem(box, out var quotaItem))
				{
					int quotaRes = SendPeerItem(outbox.Key, box, quotaItem, wasParked: false);
					// 0 = паркинг: продолжать выпускать кадры
					// в том же проходе — копить парк; выход как у основного пути
					if (quotaRes <= 0)
					{
						break;
					}
					didWork = true;
				}
				if (!TakeNextPeerItem(box, out var item, out var outboxItem))
				{
					break;
				}
				int sendResult = SendPeerItem(outbox.Key, box, item, outboxItem);
				if (sendResult >= 0)
				{
					didWork = true;
				}
				if (sendResult <= 0)
				{
					break;
				}
			}
		}
		return didWork;
	}

	// Отправка одного кадра пиру. 1 = кадр завершён (отправлен или сброшен), можно брать следующий;
	// 0 = кадр запаркован из-за лимита отправки, очередь этого пира пока не трогаем.
	private static int SendPeerItem(int peerKey, object[] peerBox, object[] item, bool wasParked)
	{
		long enqueuedTicks = ObEnqueuedTicks(item);
		WarnIfWaitedLong(item, enqueuedTicks);
		if (DropOrMaterializePosition(peerKey, item))
		{
			return 1;
		}
		// один и тот же CAS Queued→Sending для свежих и запаркованных кадров.
		// Раньше запаркованный навсегда оставался в Sending (отмена возможна
		// только из Queued), проверка cancel.IsSet у wasParked была мертва — отказавшийся
		// ждать отправитель всегда уходил в 10-секундный грейс «outcome UNKNOWN».
		// ParkAfterSendLimit возвращает кадр в Queued, поэтому отмена снова достижима
		if (!ItemTryStartSending(item))
		{
			CompleteItem(item, new Exception("cancelled by sender timeout"));
			return 1;
		}
		Action<byte, byte[]> sender;
		lock (GenLock)
		{
			int itemGeneration = ObGen(item);
			if (itemGeneration >= 0 && SessionGeneration != itemGeneration)
			{
				ClearPark(peerBox, item);
				CompleteItem(item, new Exception("stale generation"));
				return 1;
			}
			if (!PeerSenders.TryGetValue(peerKey, out sender) || sender == null)
			{
				ClearPark(peerBox, item);
				CompleteItem(item, new Exception($"peer {peerKey} gone"));
				return 1;
			}
		}
		try
		{
			byte sendKind = ObKind(item);
			byte[] sendPayload = ObPayload(item);
			if (sendKind == FrameKindJson && FrameCompression.TryCompress(sendPayload, out var packedPayload))
			{
				sendKind = FrameKindJsonDeflate;
				sendPayload = packedPayload;
			}
			sender(sendKind, sendPayload);
			NoteWire(received: false, sendKind, sendPayload?.Length ?? 0);
			ClearPark(peerBox, item);
			peerBox[BoxRetryCount] = 0;
			CompleteItem(item, null);
			return 1;
		}
		catch (Exception ex)
		{
			if (ex.GetType().Name == nameof(SnsSendLimitException))
			{
				return ParkAfterSendLimit(peerKey, peerBox, item, enqueuedTicks);
			}
			// VT205-08: SNS отверг КАДР по размеру/параметрам (k_EResultInvalidParam) —
			// это ошибка конкретного кадра, а не соединения: дропаем его, канал жив.
			if (ex.GetType().Name == nameof(SnsFrameRejectedException))
			{
				ClearPark(peerBox, item);
				CompleteItem(item, ex);
				OutboxDropped++;
				MpLog.Info($"OUTBOX drop rejected frame ({ObContext(item)}): {ex.Message}");
				return 1;
			}
			ClearPark(peerBox, item);
			CompleteItem(item, ex);
			OutboxDropped++;
			MpLog.Error($"OUTBOX drop ({ObContext(item)}): {ex.Message}");
			// таймаут записи (10с WriteTimeout) = перегруженный, но живой канал:
			// дропаем кадр и отдаём решение watchdog'ам (20-30с). Разрыв — только
			// для фатальных ошибок: частично записанный кадр десинхронизирует фрейминг
			if (!IsWriteTimeout(ex))
			{
				DisconnectPeer(peerKey, $"send failed: {ex.Message}");
			}
			return 1;
		}
	}

	private static bool IsWriteTimeout(Exception ex)
	{
		return ex is IOException ioEx
			&& ioEx.InnerException is SocketException se
			&& se.SocketErrorCode == SocketError.TimedOut;
	}

	// Кадр прождал в очереди больше секунды — предупреждение, не чаще раза в 5 с.
	private static void WarnIfWaitedLong(object[] item, long enqueuedTicks)
	{
		if (enqueuedTicks <= 0)
		{
			return;
		}
		double ageMs = (DateTime.UtcNow.Ticks - enqueuedTicks) / 10000.0;
		if (ageMs > 1000.0)
		{
			long ticks = DateTime.UtcNow.Ticks;
			long lastAgeWarningTicks = Interlocked.Read(ref _lastOutboxAgeWarnTicks);
			if (ticks - lastAgeWarningTicks > TimeSpan.FromSeconds(5.0).Ticks
				&& Interlocked.CompareExchange(ref _lastOutboxAgeWarnTicks, ticks, lastAgeWarningTicks) == lastAgeWarningTicks)
			{
				int waitedMs = (int)ageMs;
				MpLog.Info($"OUTBOX slow: kind={ObKind(item)} waited {waitedMs}ms before send ({ObContext(item)})");
			}
		}
	}

	// Позиционные кадры. Kind 4 без тела — «возьми свежий снимок в момент отправки»: тело
	// подставляется здесь, устаревший кадр сбрасывается. Kind 5 — готовый бинарный пакет:
	// сбрасывается, только если перекрыт более новым ПОЛНЫМ снимком. true = кадр сброшен.
	private static bool DropOrMaterializePosition(int peerKey, object[] item)
	{
		bool hasPayload = ObKind(item) == 4 && item[ItemPayload] is byte[] payload && payload.Length != 0;
		if (ObKind(item) == 4 && !hasPayload)
		{
			long positionSeq = ObPositionSeq(item);
			if (positionSeq > 0 && LatestPositionSeqPerPeer.TryGetValue(peerKey, out var latestSeq) && positionSeq < latestSeq)
			{
				PositionSnapshotsDropped++;
				CompleteItem(item, null);
				return true;
			}
			string positionPacket = TakePositionPacket(peerKey, positionSeq, out var vehicleCount);
			if (positionPacket == null)
			{
				CompleteItem(item, null);
				return true;
			}
			PositionBytesSent += positionPacket.Length;
			PositionPacketVehicleSum += vehicleCount;
			PositionPacketsMaterialized++;
			item[ItemPayload] = Encoding.UTF8.GetBytes(positionPacket);
		}
		// бинарные позиции (kind 5) шли reliable-with-retry без проверки свежести вообще —
		// на отставшем пире старый пакет из очереди мог уйти впереди свежего и задержать его
		// на целый повтор. НО это дельты, не полные снимки: дроп «просто
		// более старого» по последнему поставленному в очередь seq терял бы уникальное
		// обновление машины, которой не было в более новом дельта-пакете, до её следующего
		// изменения. Дропаем только когда пакет ЦЕЛИКОМ перекрыт последующим ПОЛНЫМ снимком
		// бинарный снимок позиций несёт все машины — дропить нельзя.
		if (ObKind(item) == 5)
		{
			long positionSeq = ObPositionSeq(item);
			if (positionSeq > 0
				&& LatestFullPositionSeqPerPeer.TryGetValue(peerKey, out var latestFullBinSeq)
				&& positionSeq < latestFullBinSeq)
			{
				PositionSnapshotsDropped++;
				CompleteItem(item, null);
				return true;
			}
		}
		return false;
	}

	// Транспорт отказал по лимиту отправки: кадр встаёт в парк-очередь пира с растущей
	// задержкой повтора (0), либо сбрасывается — outbox остановлен или кадр живёт >120 с (1).
	private static int ParkAfterSendLimit(int peerKey, object[] peerBox, object[] item, long enqueuedTicks)
	{
		if (OutboxRunning != 1)
		{
			// StopOutbox уже прошёл (эпоха сменилась), а кадр был в руках
			// воркера: паркинг в уже осиротевший/вычищенный бокс оставил бы
			// blocking-отправителя без исхода навсегда (гонка поймана
			// latency-тестом T3 при переходе на park-очередь)
			OutboxDropped++;
			CompleteItem(item, new Exception($"outbox stopped while sending ({ObContext(item)})"));
			return 1;
		}
		if (((peerBox[BoxParkedSinceTicks] is long parkedSinceTicks) ? parkedSinceTicks : 0) == 0L)
		{
			peerBox[BoxParkedSinceTicks] = DateTime.UtcNow.Ticks;
		}
		// дедлайн — ОБЩЕЕ время жизни кадра от enqueue (согласовано с бюджетом
		// blocking-отправителя 130+10с: кадр, отсидевший в очередях >120с,
		// дропается при первом же park-отказе, чтобы разрешение не ждало 130с).
		// Верно и для кадра, только что дошедшего до паркинга после долгой
		// low-очереди — сообщение ниже обязано говорить правду о причине
		long parkStartTicks = enqueuedTicks > 0 ? enqueuedTicks : ((long)peerBox[BoxParkedSinceTicks]);
		if (DateTime.UtcNow.Ticks - parkStartTicks > ParkDeadlineTicks)
		{
			ClearPark(peerBox, item);
			OutboxDropped++;
			MpLog.Error($"OUTBOX drop: SNS limit + frame lifetime >120s since enqueue (context {ObContext(item)})");
			CompleteItem(item, new Exception($"SNS send limit not released; frame lifetime >120s since enqueue ({ObContext(item)})"));
			return 1;
		}
		lock (peerBox)
		{
			// ПАРК-ОЧЕРЕДЬ, не слот: предыдущий код писал peerBox[BoxParked] = item
			// безусловно и молча затирал уже запаркованный кадр
			var parkQueue = ParkQueueOf(peerBox);
			if (parkQueue == null)
			{
				parkQueue = new Queue<object[]>();
				peerBox[BoxParked] = parkQueue;
			}
			parkQueue.Enqueue(item);
			Interlocked.Add(ref BoxCountersOf(peerBox)[CounterParkBytes], ObItemBytes(item));
			Interlocked.Increment(ref BoxCountersOf(peerBox)[CounterParkItems]);
			// кадр снова стоит в ОЧЕРЕДИ (парк): вернуть состояние в Queued — иначе
			// отправитель не может отменить его по таймауту (cancel взводится только
			// из Queued). Мутация только из потока воркера, гонки нет
			var obState = ObState(item);
			if (obState != null)
			{
				obState[0] = ItemQueued;
			}
			// повторная проверка ПОД локом: StopOutbox мог пройти между
			// внешним гардом и этой постановкой — тогда бокс уже осиротел
			// и кадр завершился бы с ошибкой при дрейне; достаём всё, что
			// успели запарковать, и честно завершаем
			if (OutboxRunning != 1)
			{
				while (parkQueue.Count > 0)
				{
					object[] orphan = parkQueue.Dequeue();
					ReleaseOutboxSlot(peerBox, CounterParkBytes, CounterParkItems, ObItemBytes(orphan));
					OutboxDropped++;
					CompleteItem(orphan, new Exception($"outbox stopped while sending ({ObContext(orphan)})"));
				}
				peerBox[BoxRetryAtTicks] = 0;
				peerBox[BoxParkedSinceTicks] = 0;
				return 1;
			}
			// та же гонка с одиночным дисконнектом: DrainPeerOutbox (снятие бокса
			// из реестра + дренаж) мог пройти, пока кадр был в руках воркера —
			// в тот дренаж он не попал, а запаркованный в снятый бокс кадр больше
			// никто не итерирует (ProcessOutboxPass идёт по PeerOutboxes):
			// blocking-отправитель висел бы все 130с таймаута. ReferenceEquals
			// отличает снятый бокс от НОВОГО бокса повторной регистрации ключа
			if (!PeerOutboxes.TryGetValue(peerKey, out object[] registeredBox) || !ReferenceEquals(registeredBox, peerBox))
			{
				string peerGoneReason = $"peer {peerKey} gone (outbox drained)";
				while (parkQueue.Count > 0)
				{
					object[] orphan = parkQueue.Dequeue();
					ReleaseOutboxSlot(peerBox, CounterParkBytes, CounterParkItems, ObItemBytes(orphan));
					OutboxDropped++;
					CompleteItem(orphan, new Exception(peerGoneReason));
				}
				peerBox[BoxRetryAtTicks] = 0;
				peerBox[BoxParkedSinceTicks] = 0;
				return 1;
			}
			while (parkQueue.Count > ParkQueueCapacity)
			{
				object[] overflow = parkQueue.Dequeue();
				ReleaseOutboxSlot(peerBox, CounterParkBytes, CounterParkItems, ObItemBytes(overflow));
				OutboxDropped++;
				MpLog.Error($"OUTBOX drop: park queue overflow ({ParkQueueCapacity}) (context {ObContext(overflow)})");
				CompleteItem(overflow, new Exception($"park queue overflow ({ObContext(overflow)})"));
			}
			int retryCount = (peerBox[BoxRetryCount] is int storedRetries) ? storedRetries : 0;
			retryCount++;
			peerBox[BoxRetryCount] = retryCount;
			long retryDelayMs = Math.Min(250, 25L << Math.Min(retryCount, 4));
			peerBox[BoxRetryAtTicks] = DateTime.UtcNow.AddMilliseconds(retryDelayMs).Ticks;
			return 0;
		}
	}

	private static void CompleteItem(object[] item, Exception error)
	{
		if (ObDone(item) != null)
		{
			ObErr(item)[0] = error;
			ObDone(item).Set();
		}
	}

	internal static void StopOutbox()
	{
		// под тем же гейтом, что и EnsureOutboxWorker: пара (Running, Epoch)
		// атомарна и относительно запуска воркера — без лока Stop мог врезаться
		// между чтением 0 и записью 1 в Ensure: воркер стартовал уже остановленным
		// (выходил сразу, кадры ждали следующей отправки) либо переживал Stop
		lock (OutboxWorkerGate)
		{
			OutboxRunning = 0;
			OutboxWorkerEpoch++;
		}
		var peerOutboxes = PeerOutboxes.ToArray();
		foreach (var outbox in peerOutboxes)
		{
			object[] box = outbox.Value;
			lock (box)
			{
				var parkQueue = ParkQueueOf(box);
				if (parkQueue != null)
				{
					while (parkQueue.Count > 0)
					{
						object[] parked = parkQueue.Dequeue();
						ReleaseOutboxSlot(box, CounterParkBytes, CounterParkItems, ObItemBytes(parked));
						if (ObErr(parked) != null)
						{
							ObErr(parked)[0] = new Exception("outbox drained (session stopped)");
						}
						ObDone(parked)?.Set();
					}
				}
				var highQueue = HighQueueOf(box);
				while (highQueue.TryDequeue(out var parkedItem))
				{
					ReleaseOutboxSlot(box, CounterHighBytes, CounterHighItems, ObItemBytes(parkedItem));
					if (ObErr(parkedItem) != null)
					{
						ObErr(parkedItem)[0] = new Exception("outbox drained (session stopped)");
					}
					ObDone(parkedItem)?.Set();
				}
				var regularQueue = LowQueueOf(box);
				while (regularQueue.TryDequeue(out var regularItem))
				{
					ReleaseOutboxSlot(box, CounterLowBytes, CounterLowItems, ObItemBytes(regularItem));
					if (ObErr(regularItem) != null)
					{
						ObErr(regularItem)[0] = new Exception("outbox drained (session stopped)");
					}
					ObDone(regularItem)?.Set();
				}
			}
		}
		PeerOutboxes.Clear();
	}

	// Завершение всех кадров бокса пира ошибкой «peer gone»: вызывается при одиночном
	// дисконнекте (UnregisterPeerDelegates). Раньше бокс выбрасывался из реестра молча —
	// блокирующий отправитель (передача сейва чанками) узнавал об отвале только по
	// 130-секундному таймауту ObDone.Wait.
	internal static void DrainPeerOutbox(int peerKey)
	{
		if (!PeerOutboxes.TryRemove(peerKey, out object[] box) || box == null)
		{
			return;
		}
		string reason = $"peer {peerKey} gone (outbox drained)";
		lock (box)
		{
			var parkQueue = ParkQueueOf(box);
			if (parkQueue != null)
			{
				while (parkQueue.Count > 0)
				{
					object[] parked = parkQueue.Dequeue();
					ReleaseOutboxSlot(box, CounterParkBytes, CounterParkItems, ObItemBytes(parked));
					if (ObErr(parked) != null)
					{
						ObErr(parked)[0] = new Exception(reason);
					}
					ObDone(parked)?.Set();
				}
			}
			var highQueue = HighQueueOf(box);
			while (highQueue.TryDequeue(out var parkedItem))
			{
				ReleaseOutboxSlot(box, CounterHighBytes, CounterHighItems, ObItemBytes(parkedItem));
				if (ObErr(parkedItem) != null)
				{
					ObErr(parkedItem)[0] = new Exception(reason);
				}
				ObDone(parkedItem)?.Set();
			}
			var lowQueue = LowQueueOf(box);
			while (lowQueue.TryDequeue(out var regularItem))
			{
				ReleaseOutboxSlot(box, CounterLowBytes, CounterLowItems, ObItemBytes(regularItem));
				if (ObErr(regularItem) != null)
				{
					ObErr(regularItem)[0] = new Exception(reason);
				}
				ObDone(regularItem)?.Set();
			}
		}
	}

	public static void BeginOpBuffer()
	{
		_opBufferActive = true;
		lock (_opBuffer)
		{
			_opBuffer.Clear();
		}
	}

	/// <returns>Сколько сообщений гостям пропало.</returns>
	public static int EndOpBuffer(bool flush, long worldSeq)
	{
		_opBufferActive = false;
		BufferedFrame[] bufferedFrames;
		lock (_opBuffer)
		{
			bufferedFrames = _opBuffer.ToArray();
			_opBuffer.Clear();
		}
		if (!flush)
		{
			if (bufferedFrames.Length != 0)
			{
				MpLog.Info($"OPBUFFER: discarded {bufferedFrames.Length} confirmation(s) of failed operation");
			}
			return 0;
		}
		int lost = 0;
		foreach (var buffered in bufferedFrames)
		{
			try
			{
				if (!SendBuffered(buffered, worldSeq))
				{
					lost++;
				}
			}
			catch (Exception ex)
			{
				// операция уже применена: один сбойный кадр не должен лишать гостей остальных
				MpLog.Error($"OPBUFFER: frame kind={buffered?.Kind} not sent: {ex}");
				lost++;
			}
		}
		return lost;
	}

	// false — кому-то из гостей сообщение не ушло; ушедшие со связи не в счёт
	private static bool SendBuffered(BufferedFrame buffered, long worldSeq)
	{
		byte[] payload = buffered.Payload;
		if (buffered.Kind == FrameKindJson && worldSeq > 0)
		{
			try
			{
				// рестамп — через тот же контракт MpJson, что и вся сериализация
				// NetMessage (WrapCommand): голый JsonConvert при изменении настроек
				// MpJson (конвертер/контракт) молча разошёлся бы с wire-форматом
				var message = MpJson.Deserialize<NetMessage>(Encoding.UTF8.GetString(payload));
				if (message != null)
				{
					message.WorldSeq = worldSeq;
					payload = Encoding.UTF8.GetBytes(MpJson.Serialize(message));
				}
			}
			catch (Exception exNet)
			{
				MpLog.Dbg($"NetSession.EndOpBuffer failed: {exNet.Message}");
			}
		}
		if (buffered.Recipients == null)
		{
			// ForceLow — форс BroadcastLow, переживший буферизацию (см. BufferedFrame):
			// без него BroadcastRawInternal пересчитал бы приоритет по типу кадра
			return BroadcastRawInternal(buffered.Kind, payload, buffered.ForceLow);
		}
		bool delivered = true;
		if (RouteDuringJoinWindow(buffered.Kind, payload, buffered.Recipients))
		{
			return true;
		}
		int[] recipients = buffered.Recipients;
		for (int i = 0; i < recipients.Length; i++)
		{
			int recipientPeerKey = recipients[i];
			if (!PeerSenders.ContainsKey(recipientPeerKey))
			{
				MpLog.Dbg($"OPBUFFER: recipient {recipientPeerKey} gone, delivery skipped");
				continue;
			}
			try
			{
				// подтверждение операции — КОНТРОЛЬНЫЙ кадр: раньше шло
				// в low и стояло за периодическими снимками
				SendReliableWithRetry(recipientPeerKey, buffered.Kind, payload, blocking: false,
					$"OpBuffer:{recipientPeerKey}", -1, priority: true, 0);
			}
			catch (Exception ex)
			{
				MpLog.Error($"OPBUFFER delivery to {recipientPeerKey} failed: {ex.Message}");
				delivered = false;
			}
		}
		return delivered;
	}
}
