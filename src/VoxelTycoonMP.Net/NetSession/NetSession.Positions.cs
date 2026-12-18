using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace VoxelTycoonMP.Net;

// Позиционный канал 10Гц: слияние фрагментов, слоты pending, бинарные бродкасты позиций/груза, статистика.
public partial class NetSession
{
	public static long PositionSnapshotsDropped
	{
		get => SharedState.Get<long>("VTMP.PosDropped");
		private set
		{
			SharedState.Set("VTMP.PosDropped", value);
		}
	}

	public static long PositionPacketsMaterialized
	{
		get => SharedState.Get<long>("VTMP.PosPkts");
		private set
		{
			SharedState.Set("VTMP.PosPkts", value);
		}
	}

	public static long PositionBytesSent
	{
		get => SharedState.Get<long>("VTMP.PosBytes");
		private set
		{
			SharedState.Set("VTMP.PosBytes", value);
		}
	}

	public static long PositionPacketVehicleSum
	{
		get => SharedState.Get<long>("VTMP.PosVeh");
		private set
		{
			SharedState.Set("VTMP.PosVeh", value);
		}
	}

	public static ConcurrentQueue<byte[]> PositionBinInbox => GetShared("VTMP.PositionBinInbox", () => new ConcurrentQueue<byte[]>());

	public static ConcurrentQueue<byte[]> CargoBinInbox => GetShared("VTMP.CargoBinInbox", () => new ConcurrentQueue<byte[]>());

	public static ConcurrentQueue<string> PositionInbox => GetShared("VTMP.PositionInbox", () => new ConcurrentQueue<string>());

	private static ConcurrentDictionary<int, long> LatestPositionSeqPerPeer =>
		GetShared("VTMP.PositionSeq", () => new ConcurrentDictionary<int, long>());

	// бинарные позиции (kind 5) — ДЕЛЬТЫ, не полные снимки: пакет может нести обновление
	// только по одной машине. Дроп «просто более старого» по LatestPositionSeqPerPeer терял
	// бы её обновление насовсем (до следующего изменения) — замещаемым только полным
	// снимком (периодический full-refresh несёт состояние ВСЕХ машин, а значит правда
	// перекрывает любой более старый пакет целиком).
	private static ConcurrentDictionary<int, long> LatestFullPositionSeqPerPeer =>
		GetShared("VTMP.PositionSeq.Full", () => new ConcurrentDictionary<int, long>());

	private static ConcurrentDictionary<int, object[]> PositionPendingPerPeer =>
		GetShared(KeyPosPendingPerPeer, () => new ConcurrentDictionary<int, object[]>());

	// Слот ожидающих позиций пира (object[] по той же причине, что и кадры outbox):
	// копится самое свежее состояние машин, а в пакет оно собирается в момент отправки.
	private const int SlotFragments = 0;       // Dictionary<int, string>: id машины -> её JSON-фрагмент

	private const int SlotTicketSeq = 1;       // long: номер последнего обновления слота

	private const int SlotCaptureSeconds = 2;  // double: время захвата на хосте

	private const int SlotGameSpeed = 3;       // byte: скорость игры на момент захвата

	private const int SlotWorldIdJson = 4;     // string: id мира, уже в виде JSON-литерала

	public static object[] GetPositionSlot(int peerKey)
	{
		return PositionPendingPerPeer.GetOrAdd(peerKey, (p0) => new object[]
		{
			new Dictionary<int, string>(),
			0L,
			0.0,
			(byte)1,
			"null"
		});
	}

	// JSON-продюсер kind 4 (BroadcastPositionUpdates/EnqueuePositionUpdates) удалён как мёртвый
	// код: продакшн-позиции ходят бинарным kind 5 (BroadcastPositionBinary/SendPeerPositionBinary).
	// Slot-машина ниже остаётся: её напрямую гоняет patchtest (LatencyTests/PositionStreamTests),
	// а outbox по ней материализует kind-4 кадры (DropOrMaterializePosition).

	public static void MergePositionUpdates(object[] slot, int[] vehicleIds, string[] fragmentsJson, double captureRealSeconds,
		byte gameSpeed, string worldIdJson, bool replaceAll, out long ticketSeq)
	{
		ticketSeq = 0;
		if (slot == null || slot.Length < 5)
		{
			return;
		}
		lock (slot)
		{
			var fragments = (Dictionary<int, string>)slot[SlotFragments];
			if (replaceAll)
			{
				fragments.Clear();
			}
			for (int i = 0; i < vehicleIds.Length && i < fragmentsJson.Length; i++)
			{
				fragments[vehicleIds[i]] = fragmentsJson[i];
			}
			slot[SlotCaptureSeconds] = captureRealSeconds;
			slot[SlotGameSpeed] = gameSpeed;
			slot[SlotWorldIdJson] = worldIdJson;
			slot[SlotTicketSeq] = (long)slot[SlotTicketSeq] + 1;
			ticketSeq = (long)slot[SlotTicketSeq];
		}
	}

	// seq здесь — из ХОСТОВОГО бинарного счётчика (kind 5, отдельное пространство
	// номеров): писать его в LatestPositionSeqPerPeer нельзя — тот словарь хранит
	// пер-пировые тикеты kind 4, и его единственный читатель (дроп устаревших kind 4)
	// начинал молча сбрасывать КАЖДЫЙ kind-4 кадр, как только бинарный счётчик
	// обгонял тикетный. Дроп kind 5 — только по LatestFullPositionSeqPerPeer
	public void BroadcastPositionBinary(byte[] payload, long seq, bool isFullSnapshot = false)
	{
		foreach (var peerObject in PeerObjects)
		{
			if (!ReceivesBroadcasts(peerObject.Key))
			{
				continue;
			}
			if (isFullSnapshot)
			{
				LatestFullPositionSeqPerPeer[peerObject.Key] = seq;
			}
			SendReliableWithRetry(peerObject.Key, FrameKindPositionsBin, payload, blocking: false, $"PosBin#{seq}", CurrentGeneration, priority: false, seq);
		}
	}

	/// <summary>адресная позиционная дельта — одному пиру (его зона интереса).
	/// Учёт seq идентичен BroadcastPositionBinary, но только для указанного пира.</summary>
	// как и в BroadcastPositionBinary: seq kind 5 не пишет в LatestPositionSeqPerPeer
	// (пространство тикетов kind 4), дроп kind 5 — по LatestFullPositionSeqPerPeer
	public void SendPeerPositionBinary(int peerKey, byte[] payload, long seq, bool isFullSnapshot = false)
	{
		if (!PeerObjects.ContainsKey(peerKey))
		{
			return;
		}
		if (isFullSnapshot)
		{
			LatestFullPositionSeqPerPeer[peerKey] = seq;
		}
		SendReliableWithRetry(peerKey, FrameKindPositionsBin, payload, blocking: false, $"PosBin#{seq}", CurrentGeneration, priority: false, seq);
	}

	public static string MaterializePositionsJson(Dictionary<int, string> fragments,
		long seq, double captureRealSeconds, byte gameSpeed, string worldIdJson)
	{
		var sb = new StringBuilder(128 + fragments.Count * 96);
		sb.Append("{\"fv\":1,\"wid\":").Append(worldIdJson ?? "\"?\"").Append(",\"q\":")
			.Append(seq)
			.Append(",\"t\":")
			.Append(captureRealSeconds.ToString("R", CultureInfo.InvariantCulture))
			.Append(",\"g\":")
			.Append(gameSpeed)
			.Append(",\"vs\":[");
		bool first = true;
		foreach (var fragment in fragments)
		{
			if (!string.IsNullOrEmpty(fragment.Value))
			{
				if (!first)
				{
					sb.Append(',');
				}
				sb.Append(fragment.Value);
				first = false;
			}
		}
		sb.Append("]}");
		return sb.ToString();
	}

	public static string TakePositionPacket(int peerKey, long ticketSeq, out int vehicleCount)
	{
		vehicleCount = 0;
		if (!PositionPendingPerPeer.TryGetValue(peerKey, out var slot))
		{
			return null;
		}
		lock (slot)
		{
			if ((long)slot[SlotTicketSeq] != ticketSeq)
			{
				return null;
			}
			var fragments = (Dictionary<int, string>)slot[SlotFragments];
			if (fragments.Count == 0)
			{
				return null;
			}
			string json = MaterializePositionsJson(fragments, ticketSeq, (double)slot[SlotCaptureSeconds],
				(byte)slot[SlotGameSpeed], (string)slot[SlotWorldIdJson]);
			vehicleCount = fragments.Count;
			fragments.Clear();
			return json;
		}
	}
}
