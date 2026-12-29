using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using K4os.Compression.LZ4.Streams;

namespace VoxelTycoonMP.Net;

/// <summary>Копия только что записанного мира для гостя — из готового файла, без второго сохранения.
///
/// Второе сохранение удваивало замирание хоста на каждом входе гостя (4 с вместо 2 на мире в 63 МБ).
/// Отличие копии от файла хоста одно: в ней нет привязок «личность — компания» (VT205-01). Они лежат
/// в сжатом разделе мода в конце файла, поэтому пересжимается только он, а мир копируется как есть.
/// Файл непривычного вида, привязки не нашлись или остались — false: вызывающий сохранит мир как раньше.</summary>
internal static class GuestCopy
{
	private const uint FrameMagic = 0x184D2204;

	// раздел мода — килобайты; больше этого не распаковываем
	private const int MaxSection = 64 * 1024 * 1024;

	internal static bool TryWrite(string slotPath, string copyPath, string bindingsJson, IReadOnlyCollection<string> identities)
	{
		byte[] file = File.ReadAllBytes(slotPath);
		int position = SkipFrame(file, WorldBlocks.HeadLengthOf(file));
		byte[] bindings = Encoding.UTF8.GetBytes(bindingsJson);
		int sectionStart = -1;
		int sectionEnd = -1;
		byte[] section = null;
		// хвост: по разделу на мод — длина (8 байт) и сжатые данные; длины обязаны сойтись с концом файла
		while (position >= 0 && position < file.Length)
		{
			long length = position + 8 <= file.Length ? BitConverter.ToInt64(file, position) : -1;
			if (length < 0 || length > file.Length - position - 8)
			{
				return false;
			}
			int start = position + 8;
			position = start + (int)length;
			if (length == 0 || identities.Count == 0)
			{
				continue;
			}
			byte[] content = Unpack(file, start, (int)length);
			if (content == null)
			{
				return false;
			}
			int found = IndexOf(content, bindings);
			if (found >= 0)
			{
				if (section != null)
				{
					return false;
				}
				Blank(content, found, bindings.Length);
				section = content;
				sectionStart = start;
				sectionEnd = position;
			}
			if (ContainsAny(content, identities))
			{
				return false;
			}
		}
		if (position < 0 || section == null && identities.Count > 0)
		{
			return false;
		}
		using var output = new FileStream(copyPath, FileMode.Create, FileAccess.Write, FileShare.None);
		if (section == null)
		{
			output.Write(file, 0, file.Length);
			return true;
		}
		byte[] packed = Pack(section);
		output.Write(file, 0, sectionStart - 8);
		output.Write(BitConverter.GetBytes((long)packed.Length), 0, 8);
		output.Write(packed, 0, packed.Length);
		output.Write(file, sectionEnd, file.Length - sectionEnd);
		return true;
	}

	// Конец сжатого тела мира по длинам его блоков, без распаковки; -1 — это не оно
	private static int SkipFrame(byte[] file, int position)
	{
		if (position < 0 || position + 7 > file.Length || BitConverter.ToUInt32(file, position) != FrameMagic)
		{
			return -1;
		}
		int flags = file[position + 4];
		int blockChecksum = (flags & 0x10) != 0 ? 4 : 0;
		int contentChecksum = (flags & 0x04) != 0 ? 4 : 0;
		long next = position + 7L + ((flags & 0x08) != 0 ? 8 : 0) + ((flags & 0x01) != 0 ? 4 : 0);
		while (next + 4 <= file.Length)
		{
			uint size = BitConverter.ToUInt32(file, (int)next) & 0x7FFFFFFF;
			next += 4;
			if (size == 0)
			{
				next += contentChecksum;
				return next <= file.Length ? (int)next : -1;
			}
			next += size + blockChecksum;
		}
		return -1;
	}

	private static byte[] Unpack(byte[] file, int start, int length)
	{
		using var body = LZ4Stream.Decode(new MemoryStream(file, start, length, false), null, leaveOpen: false);
		using var content = new MemoryStream();
		byte[] buffer = new byte[65536];
		int read;
		while ((read = body.Read(buffer, 0, buffer.Length)) > 0)
		{
			content.Write(buffer, 0, read);
			if (content.Length > MaxSection)
			{
				return null;
			}
		}
		return content.ToArray();
	}

	private static byte[] Pack(byte[] content)
	{
		using var output = new MemoryStream();
		using (var body = LZ4Stream.Encode(output, null, leaveOpen: true))
		{
			body.Write(content, 0, content.Length);
		}
		return output.ToArray();
	}

	// Пустой список той же длины: длины строк вокруг не меняются, пробелы JSON пропускает
	private static void Blank(byte[] content, int start, int length)
	{
		for (int i = 0; i < length; i++)
		{
			content[start + i] = (byte)' ';
		}
		content[start] = (byte)'[';
		content[start + length - 1] = (byte)']';
	}

	private static bool ContainsAny(byte[] content, IReadOnlyCollection<string> identities)
	{
		foreach (string identity in identities)
		{
			if (IndexOf(content, Encoding.UTF8.GetBytes(identity)) >= 0)
			{
				return true;
			}
		}
		return false;
	}

	private static int IndexOf(byte[] content, byte[] needle)
	{
		for (int at = 0; at <= content.Length - needle.Length; at++)
		{
			at = Array.IndexOf(content, needle[0], at, content.Length - needle.Length - at + 1);
			if (at < 0)
			{
				return -1;
			}
			int matched = 1;
			while (matched < needle.Length && content[at + matched] == needle[matched])
			{
				matched++;
			}
			if (matched == needle.Length)
			{
				return at;
			}
		}
		return -1;
	}
}
