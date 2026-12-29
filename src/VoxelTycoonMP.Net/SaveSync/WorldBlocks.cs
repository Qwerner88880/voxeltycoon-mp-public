using System;
using System.Collections.Generic;
using System.IO;
using K4os.Compression.LZ4.Streams;

namespace VoxelTycoonMP.Net;

/// <summary>Файл мира, разложенный на куски, чтобы докачивать недостающее, а не весь мир заново.
///
/// Файл сейва — заголовок, сжатое тело (LZ4) и хвост с модами. Каждое подключение хост сохраняет мир
/// заново, и сжатый файл выходит другим почти целиком, хотя сам мир за минуту почти не изменился.
/// Поэтому на куски режется распакованное содержимое, а границы ставятся по самим данным: вставка в
/// середине меняет один-два куска, остальные узнаются по хэшу. Собранный файл байт в байт равен
/// файлу хоста — это проверяют и хост (до предложения), и гость (по хэшу файла).</summary>
internal sealed class WorldBlocks
{
	// границы кусков обязаны совпадать у хоста и гостя: менять только вместе с номером протокола
	private const int MinBlock = 8 * 1024;

	private const int MaxBlock = 128 * 1024;

	// в среднем 32 КБ сверх минимума
	private const ulong CutMask = 0x7FFFUL << 49;

	// список обязан помещаться в одно сообщение Steam (512 КБ); мир крупнее качается целиком
	private const int MaxBlocks = 16000;

	internal const int MaxContent = 512 * 1024 * 1024;

	private const int EntrySize = 12;

	private const ulong HashSeed = 14695981039346656037UL;

	private const ulong HashPrime = 1099511628211UL;

	private struct Block
	{
		public ulong Hash;

		public int Offset;

		public int Length;
	}

	// заголовок + распакованное тело + хвост подряд
	private readonly byte[] _content;

	private readonly int _headLength;

	private readonly int _bodyLength;

	private readonly Block[] _blocks;

	private readonly bool[] _held;

	private WorldBlocks(byte[] content, int headLength, int bodyLength, Block[] blocks, bool held)
	{
		_content = content;
		_headLength = headLength;
		_bodyLength = bodyLength;
		_blocks = blocks;
		_held = new bool[blocks.Length];
		if (held)
		{
			for (int i = 0; i < _held.Length; i++)
			{
				_held[i] = true;
			}
		}
	}

	internal int Count => _blocks.Length;

	internal int HeldCount
	{
		get
		{
			int count = 0;
			foreach (bool held in _held)
			{
				count += held ? 1 : 0;
			}
			return count;
		}
	}

	internal bool Complete => HeldCount == _blocks.Length;

	/// <summary>Сколько процентов мира уже есть, по объёму.</summary>
	internal int HeldPercent
	{
		get
		{
			long bytes = 0;
			for (int i = 0; i < _blocks.Length; i++)
			{
				bytes += _held[i] ? _blocks[i].Length : 0;
			}
			return (int)(bytes * 100 / Math.Max(1, _content.Length));
		}
	}

	/// <summary>Разложить файл мира. <paramref name="cutShort"/> — файл обрывается на полуслове
	/// (скачивание прервалось): берётся всё, что удалось распаковать. null — нечего раскладывать.</summary>
	internal static WorldBlocks FromFile(byte[] file, int fileLength, bool cutShort)
	{
		using var input = new MemoryStream(file, 0, fileLength, false);
		int headLength = ReadHeadLength(input);
		if (headLength < 0 || headLength >= fileLength)
		{
			return null;
		}
		using var content = new MemoryStream(Math.Min(MaxContent, fileLength * 3));
		content.Write(file, 0, headLength);
		input.Position = headLength;
		bool whole = Unpack(input, content, cutShort);
		int bodyLength = (int)content.Length - headLength;
		if (whole)
		{
			content.Write(file, (int)input.Position, fileLength - (int)input.Position);
		}
		if (content.Length > MaxContent)
		{
			return null;
		}
		byte[] bytes = content.GetBuffer();
		int length = (int)content.Length;
		var blocks = Cut(bytes, length);
		if (cutShort && blocks.Count > 0)
		{
			// последний кусок оборван не по данным, а там, где кончилось скачанное
			blocks.RemoveAt(blocks.Count - 1);
		}
		return blocks.Count == 0 || blocks.Count > MaxBlocks
			? null
			: new WorldBlocks(bytes, headLength, bodyLength, blocks.ToArray(), held: true);
	}

	internal static int HeadLengthOf(byte[] file)
	{
		using var input = new MemoryStream(file, false);
		return ReadHeadLength(input);
	}

	// Версия (число переменной длины), длина метаданных (8 байт) и сами метаданные
	private static int ReadHeadLength(Stream input)
	{
		int next;
		do
		{
			next = input.ReadByte();
		}
		while (next >= 0x80);
		byte[] lengthBytes = new byte[8];
		if (next < 0 || input.Read(lengthBytes, 0, 8) != 8)
		{
			return -1;
		}
		long metadata = BitConverter.ToInt64(lengthBytes, 0);
		return metadata < 0 || metadata > input.Length - input.Position ? -1 : (int)(input.Position + metadata);
	}

	// true — тело распаковано до конца, и input стоит сразу за ним
	private static bool Unpack(MemoryStream input, MemoryStream content, bool cutShort)
	{
		byte[] buffer = new byte[65536];
		try
		{
			using var body = LZ4Stream.Decode(input, null, leaveOpen: true);
			int read;
			while ((read = body.Read(buffer, 0, buffer.Length)) > 0)
			{
				content.Write(buffer, 0, read);
				if (content.Length > MaxContent)
				{
					return false;
				}
			}
			return !cutShort;
		}
		catch (Exception ex) when (cutShort)
		{
			// так и должно быть: файл кончился посреди сжатого блока
			MpLog.Info($"BLOCKS: тело мира распаковано, {content.Length}B до места обрыва ({ex.GetType().Name})");
			return false;
		}
	}

	/// <summary>Файл мира из собранных кусков.</summary>
	internal byte[] ToFile()
	{
		using var output = new MemoryStream(_content.Length / 2 + 65536);
		output.Write(_content, 0, _headLength);
		using (var body = LZ4Stream.Encode(output, null, leaveOpen: true))
		{
			body.Write(_content, _headLength, _bodyLength);
		}
		int tail = _headLength + _bodyLength;
		output.Write(_content, tail, ContentLength() - tail);
		return output.ToArray();
	}

	private int ContentLength()
	{
		var last = _blocks[_blocks.Length - 1];
		return last.Offset + last.Length;
	}

	/// <summary>Список кусков для гостя.</summary>
	internal string ToIndex()
	{
		using var output = new MemoryStream();
		using (var writer = new BinaryWriter(output))
		{
			writer.Write(_headLength);
			writer.Write(_bodyLength);
			foreach (var block in _blocks)
			{
				writer.Write(block.Hash);
				writer.Write(block.Length);
			}
		}
		return Convert.ToBase64String(output.ToArray());
	}

	/// <summary>Пустая заготовка мира по списку хоста; null — список негодный, качать целиком.</summary>
	internal static WorldBlocks FromIndex(string index)
	{
		byte[] bytes = Convert.FromBase64String(index);
		int count = (bytes.Length - 8) / EntrySize;
		if (count < 1 || count > MaxBlocks || bytes.Length != 8 + count * EntrySize)
		{
			return null;
		}
		using var reader = new BinaryReader(new MemoryStream(bytes));
		int headLength = reader.ReadInt32();
		int bodyLength = reader.ReadInt32();
		var blocks = new Block[count];
		int offset = 0;
		for (int i = 0; i < count; i++)
		{
			blocks[i] = new Block { Hash = reader.ReadUInt64(), Length = reader.ReadInt32(), Offset = offset };
			if (blocks[i].Length < 1 || blocks[i].Length > MaxBlock || offset > MaxContent - blocks[i].Length)
			{
				return null;
			}
			offset += blocks[i].Length;
		}
		return headLength < 0 || bodyLength < 0 || (long)headLength + bodyLength > offset
			? null
			: new WorldBlocks(new byte[offset], headLength, bodyLength, blocks, held: false);
	}

	/// <summary>Взять из другого мира все куски, которые есть и в этом.</summary>
	internal void TakeFrom(WorldBlocks other)
	{
		var found = new Dictionary<ulong, int>(other._blocks.Length);
		for (int i = 0; i < other._blocks.Length; i++)
		{
			if (other._held[i])
			{
				found[other._blocks[i].Hash] = i;
			}
		}
		for (int i = 0; i < _blocks.Length; i++)
		{
			if (!_held[i] && found.TryGetValue(_blocks[i].Hash, out int source) && other._blocks[source].Length == _blocks[i].Length)
			{
				Buffer.BlockCopy(other._content, other._blocks[source].Offset, _content, _blocks[i].Offset, _blocks[i].Length);
				_held[i] = true;
			}
		}
	}

	/// <summary>Какие куски уже есть: по биту на кусок.</summary>
	internal string HeldMask()
	{
		byte[] mask = new byte[(_held.Length + 7) / 8];
		for (int i = 0; i < _held.Length; i++)
		{
			if (_held[i])
			{
				mask[i / 8] |= (byte)(1 << (i % 8));
			}
		}
		return Convert.ToBase64String(mask);
	}

	/// <summary>Содержимое кусков, которых у гостя нет, подряд; null — отметки не подходят.</summary>
	internal byte[] MissingFor(string heldMask)
	{
		byte[] mask = Convert.FromBase64String(heldMask);
		if (mask.Length != (_blocks.Length + 7) / 8)
		{
			return null;
		}
		using var output = new MemoryStream();
		for (int i = 0; i < _blocks.Length; i++)
		{
			if ((mask[i / 8] & (1 << (i % 8))) == 0)
			{
				output.Write(_content, _blocks[i].Offset, _blocks[i].Length);
			}
		}
		return output.ToArray();
	}

	/// <summary>Разложить по местам присланные куски; при обрыве — сколько пришло целиком.</summary>
	internal void Accept(byte[] missing, int length)
	{
		int offset = 0;
		for (int i = 0; i < _blocks.Length; i++)
		{
			if (_held[i])
			{
				continue;
			}
			if (offset + _blocks[i].Length > length)
			{
				return;
			}
			Buffer.BlockCopy(missing, offset, _content, _blocks[i].Offset, _blocks[i].Length);
			_held[i] = true;
			offset += _blocks[i].Length;
		}
	}

	private static List<Block> Cut(byte[] bytes, int length)
	{
		var blocks = new List<Block>(length / (32 * 1024) + 1);
		var gear = BuildGear();
		int start = 0;
		while (start < length)
		{
			int least = Math.Min(length, start + MinBlock);
			int most = Math.Min(length, start + MaxBlock);
			ulong hash = HashSeed;
			ulong rolling = 0;
			int position = start;
			while (position < least)
			{
				byte value = bytes[position++];
				hash = unchecked((hash ^ value) * HashPrime);
				rolling = unchecked((rolling << 1) + gear[value]);
			}
			while (position < most && (rolling & CutMask) != 0)
			{
				byte value = bytes[position++];
				hash = unchecked((hash ^ value) * HashPrime);
				rolling = unchecked((rolling << 1) + gear[value]);
			}
			blocks.Add(new Block { Hash = hash, Offset = start, Length = position - start });
			start = position;
		}
		return blocks;
	}

	// Постоянная таблица случайных чисел (splitmix64): одинакова у хоста и гостя
	private static ulong[] BuildGear()
	{
		var gear = new ulong[256];
		ulong state = 0x564F58454C4D5031UL;
		for (int i = 0; i < gear.Length; i++)
		{
			unchecked
			{
				state += 0x9E3779B97F4A7C15UL;
				ulong mixed = (state ^ (state >> 30)) * 0xBF58476D1CE4E5B9UL;
				mixed = (mixed ^ (mixed >> 27)) * 0x94D049BB133111EBUL;
				gear[i] = mixed ^ (mixed >> 31);
			}
		}
		return gear;
	}
}
