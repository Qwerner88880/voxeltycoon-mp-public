using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Net;

// Докачка (WorldBlocks). Гость говорит в Hello, что часть мира у него есть: осталась от прерванного
// скачивания или от прошлого входа. Тогда хост кладёт в SaveOffer список кусков, гость отмечает в
// SaveRequest свои, и по тем же чанкам приходят только недостающие. Гостю без кусков мир идёт
// целиком, как и раньше; не сошёлся хэш собранного файла — куски выбрасываются, и следующая
// попытка качает мир целиком.
public partial class SaveSync
{
	// мир большего размера на диске не оставляем
	private const int LastWorldLimit = 256 * 1024 * 1024;

	private readonly object _hostBlocksGate = new();

	// хост: куски предложенного файла, нужны до конца его передачи
	private WorldBlocks _hostBlocks;

	private string _hostBlocksHash;

	// гость: недокачанные чанки (как пришли, сжатые) и мир, собираемый по списку хоста
	private MemoryStream _partial;

	private bool _partialMissingOnly;

	private WorldBlocks _pieces;

	// идущая передача несёт только недостающие куски
	private bool _incomingMissingOnly;

	/// <summary>Последний мир, полученный от хоста: после обрыва в игре или при следующем входе
	/// докачивается только изменившееся. Файл один и перезаписывается.</summary>
	internal Func<string> LastWorldPath = () => $"{MpSettings.Directory}/last_world.bin";

	/// <summary>Гость: есть ли что предложить хосту вместо скачивания с нуля.</summary>
	internal static bool HoldsWorldPieces
	{
		get
		{
			var instance = _instance;
			return instance != null && (instance._pieces != null || instance._partial != null || File.Exists(instance.LastWorldPath()));
		}
	}

	// ── хост ──

	// Список кусков для SaveOffer; null — докачки не будет, мир уйдёт целиком
	private string BuildWorldIndex(byte[] file, string hash)
	{
		try
		{
			var watch = System.Diagnostics.Stopwatch.StartNew();
			var blocks = WorldBlocks.FromFile(file, file.Length, cutShort: false);
			// гость соберёт файл тем же способом: не вышел одинаковым здесь — не выйдет и у него
			if (blocks == null || ComputeHash(blocks.ToFile()) != hash)
			{
				MpLog.Info("BLOCKS: файл мира не собирается обратно байт в байт — гость получит его целиком");
				ForgetHostBlocks();
				return null;
			}
			lock (_hostBlocksGate)
			{
				_hostBlocks = blocks;
				_hostBlocksHash = hash;
			}
			MpLog.Info($"BLOCKS: {blocks.Count} кусков мира за {watch.ElapsedMilliseconds} мс");
			return blocks.ToIndex();
		}
		catch (Exception ex)
		{
			MpLog.Error($"BLOCKS: мир не разложен на куски, уйдёт целиком: {ex.Message}");
			ForgetHostBlocks();
			return null;
		}
	}

	private void ForgetHostBlocks()
	{
		lock (_hostBlocksGate)
		{
			_hostBlocks = null;
			_hostBlocksHash = null;
		}
	}

	// Сжатые недостающие куски; null — слать мир целиком (отметок нет или они к другому файлу)
	private byte[] PackMissing(string heldBlocks, string fileHash, int wholeLength)
	{
		if (string.IsNullOrEmpty(heldBlocks))
		{
			return null;
		}
		WorldBlocks blocks;
		lock (_hostBlocksGate)
		{
			blocks = _hostBlocksHash == fileHash ? _hostBlocks : null;
		}
		try
		{
			byte[] missing = blocks?.MissingFor(heldBlocks);
			if (missing == null || missing.Length == 0)
			{
				MpLog.Info("BLOCKS: отметки гостя не к этому файлу — мир уходит целиком");
				return null;
			}
			byte[] packed = Gzip(missing);
			MpLog.Info($"BLOCKS: гостю не хватает {missing.Length}B, в сжатом виде {packed.Length}B (целиком {wholeLength}B)");
			return packed.Length < wholeLength ? packed : null;
		}
		catch (Exception ex)
		{
			MpLog.Error($"BLOCKS: недостающие куски не собраны, мир уходит целиком: {ex.Message}");
			return null;
		}
	}

	private static byte[] Gzip(byte[] bytes)
	{
		using var output = new MemoryStream();
		using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
		{
			gzip.Write(bytes, 0, bytes.Length);
		}
		return output.ToArray();
	}

	// ── гость ──

	// Приём прерван: скачанное остаётся для следующей попытки
	private void KeepPartial(MemoryStream received)
	{
		if (received != null && received.Length > 0 && _incomingCompressed && !_incomingIsExport)
		{
			_partial = received;
			_partialMissingOnly = _incomingMissingOnly;
			MpLog.Info($"BLOCKS: приём прерван, {received.Length}B остаются для докачки");
		}
		_incomingMissingOnly = false;
	}

	// Отметки «эти куски есть» для SaveRequest; null — качать мир целиком
	private string TakeHeldBlocks(NetMessage offer)
	{
		if (string.IsNullOrEmpty(offer.WorldIndex))
		{
			return null;
		}
		try
		{
			var world = WorldBlocks.FromIndex(offer.WorldIndex);
			if (world == null)
			{
				MpLog.Error("BLOCKS: список кусков от хоста негодный — качаем мир целиком");
				return null;
			}
			CollectHeldPieces(world);
			_partial = null;
			_pieces = world;
			if (world.HeldCount == 0)
			{
				_pieces = null;
				return null;
			}
			MpLog.Info($"BLOCKS: уже есть {world.HeldCount} из {world.Count} кусков мира ({world.HeldPercent}%)");
			return world.HeldMask();
		}
		catch (Exception ex)
		{
			MpLog.Error($"BLOCKS: докачка не удалась, качаем мир целиком: {ex.Message}");
			ForgetPieces();
			return null;
		}
	}

	private void CollectHeldPieces(WorldBlocks world)
	{
		byte[] received = _partial == null ? null : GunzipPrefix(_partial);
		if (_pieces != null)
		{
			if (received != null && _partialMissingOnly)
			{
				_pieces.Accept(received, received.Length);
			}
			world.TakeFrom(_pieces);
		}
		if (received != null && !_partialMissingOnly)
		{
			var partial = WorldBlocks.FromFile(received, received.Length, cutShort: true);
			if (partial != null)
			{
				world.TakeFrom(partial);
			}
		}
		if (!world.Complete && File.Exists(LastWorldPath()))
		{
			byte[] last = File.ReadAllBytes(LastWorldPath());
			// cutShort: недописанный файл — тоже источник кусков, а не ошибка
			var previous = WorldBlocks.FromFile(last, last.Length, cutShort: true);
			if (previous != null)
			{
				world.TakeFrom(previous);
			}
		}
	}

	// Собрать файл мира из своих и присланных кусков. Не сошлось — файл не пройдёт сверку хэша
	private byte[] AssembleWorld(byte[] missing)
	{
		var world = _pieces;
		if (world == null)
		{
			throw new InvalidDataException("no world index");
		}
		world.Accept(missing, missing.Length);
		if (!world.Complete)
		{
			throw new InvalidDataException($"{world.Count - world.HeldCount} world blocks are missing");
		}
		return world.ToFile();
	}

	// Куски подвели или больше не нужны; fromDisk — и прошлый мир тоже
	internal void ForgetPieces(bool fromDisk = true)
	{
		_partial = null;
		_pieces = null;
		if (!fromDisk)
		{
			return;
		}
		try
		{
			File.Delete(LastWorldPath());
		}
		catch (Exception ex)
		{
			MpLog.Error($"BLOCKS: прошлый мир не удалён: {ex.Message}");
		}
	}

	// Мир проверен: он — источник кусков для следующих входов
	private void RememberWorld(byte[] file)
	{
		ForgetPieces(fromDisk: false);
		if (file.Length > LastWorldLimit)
		{
			return;
		}
		ThreadPool.QueueUserWorkItem(_ =>
		{
			try
			{
				string path = LastWorldPath();
				Directory.CreateDirectory(Path.GetDirectoryName(path));
				WriteFileAtomically(path, file);
			}
			catch (Exception ex)
			{
				MpLog.Info($"BLOCKS: последний мир не сохранён для докачки: {ex.Message}");
			}
		});
	}

	// Начало сжатых данных: распаковывается всё до места обрыва
	private static byte[] GunzipPrefix(MemoryStream packed)
	{
		using var output = new MemoryStream();
		try
		{
			using var input = new MemoryStream(packed.GetBuffer(), 0, (int)packed.Length, false);
			using var gzip = new GZipStream(input, CompressionMode.Decompress);
			byte[] buffer = new byte[81920];
			int read;
			while (output.Length < WorldBlocks.MaxContent && (read = gzip.Read(buffer, 0, buffer.Length)) > 0)
			{
				output.Write(buffer, 0, read);
			}
		}
		catch (Exception ex)
		{
			MpLog.Info($"BLOCKS: до места обрыва распаковано {output.Length}B ({ex.GetType().Name})");
		}
		return output.ToArray();
	}
}
