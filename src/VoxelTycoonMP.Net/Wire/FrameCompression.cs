using System;
using System.IO;
using System.IO.Compression;
using System.Threading;

namespace VoxelTycoonMP.Net;

/// <summary>Сжатие JSON-кадров (вид 1 → вид 8). Ключи JSON повторяются из кадра в кадр, поэтому
/// deflate даёт 5–15× на больших пачках (StatsSync, списки зданий, реплеи); мелкие кадры
/// не трогаем — там выигрыш меньше накладных расходов. Сжимает поток отправки, не игровой.</summary>
internal static class FrameCompression
{
	public const int MinSize = 300;

	// предохранитель от «бомбы»: развёрнутый кадр не больше лимита фрейма транспорта
	// (значение — из самой константы транспорта, разъехаться они больше не могут)
	private const int MaxInflated = TcpPeerConnection.MaxFrameSize;

	private static long _rawBytes;

	private static long _wireBytes;

	private static long _rawTotal;

	private static long _wireTotal;

	// лок для ПАРЫ интервал-счётчиков: TakeSummary забирает raw/wire одним куском,
	// а без лока два независимых обмена склеивали wire этого кадра с raw другого
	// интервала (репорт Liveness). Totals читаются lock-free — там Interlocked
	private static readonly object Gate = new();

	// F7: рабочие буферы переиспользуются потоком, а не аллоцируются на каждый кадр
	// (сжатие гонит единственный outbox-воркер, развёртку — read-потоки пиров).
	// ThreadStatic: общий статический буфер гонялся бы между пер-пировыми потоками
	[ThreadStatic]
	private static MemoryStream _compressStream;

	[ThreadStatic]
	private static byte[] _decompressScratch;

	[ThreadStatic]
	private static byte[] _decompressBuffer;

	public static bool TryCompress(byte[] json, out byte[] packed)
	{
		packed = null;
		if (json == null || json.Length < MinSize)
		{
			return false;
		}
		try
		{
			// переиспользуем MemoryStream потока: SetLength(0) сбрасывает содержимое,
			// но сохраняет ёмкость (растёт только на кадрах крупнее прежнего максимума);
			// неудачная попытка сбрасывается следующим кадром
			var output = _compressStream ??= new MemoryStream(json.Length / 3 + 32);
			output.SetLength(0);
			using (var deflate = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
			{
				deflate.Write(json, 0, json.Length);
			}
			// проигрыш или выигрыш меньше 15% — шлём как есть
			if (output.Length >= json.Length * 0.85)
			{
				return false;
			}
			packed = output.ToArray();
			lock (Gate)
			{
				_rawBytes += json.Length;
				_wireBytes += packed.Length;
			}
			Interlocked.Add(ref _rawTotal, json.Length);
			Interlocked.Add(ref _wireTotal, packed.Length);
			return true;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("FrameCompression.TryCompress", swallowed);
			packed = null;
			return false;
		}
	}

	public static bool TryDecompress(byte[] packed, out byte[] json)
	{
		return TryDecompress(packed, MaxInflated, out json);
	}

	public static bool TryDecompress(byte[] packed, int maxInflated, out byte[] json)
	{
		json = null;
		try
		{
			int limit = Math.Max(1, Math.Min(maxInflated, MaxInflated));
			using var input = new MemoryStream(packed);
			using var deflate = new DeflateStream(input, CompressionMode.Decompress);
			// оценка ×6 — для типовых кадров, но не выше MaxInflated: длину кадра выбирает
			// отправитель, и без клампа кадр на лимите транспорта аллоцировал бы 192МБ до первого байта
			int capacity = Math.Min(packed.Length * 6, limit);
			// накопитель и скретч — переиспользуемые буферы потока чтения; наружу уходит
			// только точная копия, сами буферы метод не покидают
			byte[] acc = _decompressBuffer;
			if (acc == null || acc.Length < capacity)
			{
				_decompressBuffer = acc = new byte[capacity];
			}
			byte[] buffer = _decompressScratch ??= new byte[16384];
			int length = 0;
			int read;
			while ((read = deflate.Read(buffer, 0, buffer.Length)) > 0)
			{
				if (length + read > limit)
				{
					MpLog.Info($"FrameCompression: развёрнутый кадр больше лимита {limit} — отброшен");
					return false;
				}
				if (length + read > acc.Length)
				{
					// рост с запасом (×2), но не выше предохранителя
					var bigger = new byte[Math.Min(limit, Math.Max(length + read, acc.Length * 2))];
					Buffer.BlockCopy(acc, 0, bigger, 0, length);
					_decompressBuffer = acc = bigger;
				}
				Buffer.BlockCopy(buffer, 0, acc, length, read);
				length += read;
			}
			json = new byte[length];
			Buffer.BlockCopy(acc, 0, json, 0, length);
			return true;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("FrameCompression.TryDecompress", swallowed);
			return false;
		}
	}

	/// <summary>За всё время: сколько JSON-байт сжато и сколько ушло (для отчёта здоровья).</summary>
	public static string TotalsSummary()
	{
		long raw = Interlocked.Read(ref _rawTotal);
		long wire = Interlocked.Read(ref _wireTotal);
		return raw == 0 ? "ещё не сжималось" : $"{raw / 1024} КБ -> {wire / 1024} КБ (в {(double)raw / Math.Max(1, wire):0.0} раза меньше)";
	}

	/// <summary>Накопительно: исходный объём сжатых кадров и ушедший в сеть.</summary>
	internal static void ReadTotals(out long raw, out long wire)
	{
		raw = Interlocked.Read(ref _rawTotal);
		wire = Interlocked.Read(ref _wireTotal);
	}

	/// <summary>Сколько JSON-байт сжато и сколько ушло в сеть с прошлого вызова.</summary>
	public static string TakeSummary()
	{
		long raw;
		long wire;
		lock (Gate)
		{
			raw = _rawBytes;
			wire = _wireBytes;
			_rawBytes = 0;
			_wireBytes = 0;
		}
		return $"z={raw}->{wire}";
	}
}
