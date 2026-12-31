using System;
using System.Threading;

namespace VoxelTycoonMP.Net;

// Счётчики того, что реально прошло по проводу (после сжатия), по видам кадров — для показателей.
// Заголовки самих транспортов не считаются. Сетевые потоки пишут только Interlocked.
public partial class NetSession
{
	private const int WireKinds = 9;

	// на вид кадра две клетки: байты и кадры; сперва отправленное, потом принятое
	internal const int WireReceivedOffset = WireKinds * 2;

	// слот AppDomain по той же причине, что и TxBytes: пишут разные копии сборки
	private static long[] WireCounters => GetShared("VTMP.Net.Wire", () => new long[WireKinds * 4]);

	private static void NoteWire(bool received, byte kind, int payloadLength)
	{
		var counters = WireCounters;
		int index = (received ? WireReceivedOffset : 0) + (kind < WireKinds ? kind : 0) * 2;
		// +9 — заголовок кадра мода, как в прежнем учёте отправки
		Interlocked.Add(ref counters[index], payloadLength + 9);
		Interlocked.Increment(ref counters[index + 1]);
	}

	internal static long[] ReadWireCounters()
	{
		var counters = WireCounters;
		var copy = new long[counters.Length];
		for (int i = 0; i < copy.Length; i++)
		{
			copy[i] = Interlocked.Read(ref counters[i]);
		}
		return copy;
	}

	/// <summary>Кадры и байты, ждущие отправки по всем пирам.</summary>
	internal static void ReadOutboxTotals(out long items, out long bytes)
	{
		items = 0;
		bytes = 0;
		foreach (var outbox in PeerOutboxes.ToArray())
		{
			object[] box = outbox.Value;
			if (box.Length > BoxCounters && box[BoxCounters] is long[] counters)
			{
				items += Interlocked.Read(ref counters[CounterHighItems]) + Interlocked.Read(ref counters[CounterLowItems])
					+ Interlocked.Read(ref counters[CounterParkItems]);
				bytes += Interlocked.Read(ref counters[CounterHighBytes]) + Interlocked.Read(ref counters[CounterLowBytes])
					+ Interlocked.Read(ref counters[CounterParkBytes]);
			}
		}
	}
}
