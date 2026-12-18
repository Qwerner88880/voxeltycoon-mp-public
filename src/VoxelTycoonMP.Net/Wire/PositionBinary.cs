using System;
using System.IO;
using System.Text;

namespace VoxelTycoonMP.Net;

// Двоичный формат пакета позиций транспорта: 16-битное квантование позиции и скорости, хеш мира в заголовке.
public static class PositionBinary
{
	// v2 (фаза 7B) — int16-квантование позиций вдоль пути (×64 → ошибка ≤1/128 юнита,
	// невидима при интерполяции) и скорости (×16, точность 0.0625 — extrapolation-дрожь
	// <0.013 юнита на 200 мс). Диапазоны проверены: |pos| ≤ 511.98 (се­гменты пути короче),
	// |vel| ≤ 2047 (поезда ≤ ~35). Записи вне диапазона/NaN пропускаются ЦЕЛИКОМ на
	// упаковке и пакет отклоняется на распаковке (частично применённый снимок хуже
	// отброшенного). VehicleId/AssetId НЕ сокращаются (план, п.4). Обе стороны всегда
	// одной сборки (протокол с жёстким гейтом версии) — согласование версий формата
	// не нужно, несовместимым отказ приходит на Hello.
	// v3: FrontAssetId/RearAssetId расширены с int16 до полного int32 — до v3 они
	// сокращались (вопреки плану, п.4); int16 остались только у квантованных
	// величин (frontPosQ/velQ/rearPosQ) и координат X/Y/Z.
	private const byte Version = 4;

	private const float PosQuant = 64f;

	private const float PosDequant = 1f / 64f;

	private const float VelQuant = 16f;

	private const float VelDequant = 1f / 16f;

	private static int _droppedEntries;

	private static int _dropLogs;

	private static bool TryQuantize(float v, float quant, out short result)
	{
		result = 0;
		if (float.IsNaN(v) || float.IsInfinity(v))
		{
			return false;
		}
		float scaled = v * quant;
		if (scaled is < (-32767f) or > 32767f)
		{
			return false;
		}
		result = (short)Math.Round(scaled);
		return true;
	}

	// X/Y/Z пакуются в short: координата за пределами диапазона раньше
	// молча заворачивалась при (short)-касте — телепорт-баг далеко от начала координат.
	// Такую запись целиком пропускаем, а не отправляем повреждённой.
	private static bool FitsShort(int v)
	{
		return v is >= short.MinValue and <= short.MaxValue;
	}

	private static bool IsFiniteEntry(PositionEntry e, out short frontPosQ, out short velQ, out short rearPosQ)
	{
		frontPosQ = velQ = rearPosQ = 0;
		if (!TryQuantize(e.FrontPos, PosQuant, out frontPosQ)
			|| !TryQuantize(e.Velocity, VelQuant, out velQ)
			|| !FitsShort(e.FrontX)
			|| !FitsShort(e.FrontY)
			|| !FitsShort(e.FrontZ))
		{
			return false;
		}
		if (e.HasRear
			&& (!TryQuantize(e.RearPos, PosQuant, out rearPosQ)
				// хвост пакуется теми же (short)-кастами (Pack пишет RearX/Y/Z):
				// без проверок заворачивался так же, как голова до фикса — «телепорт-баг»
				|| !FitsShort(e.RearX)
				|| !FitsShort(e.RearY)
				|| !FitsShort(e.RearZ)))
		{
			return false;
		}
		return true;
	}

	private static bool IsFiniteEntry(PositionEntry e)
	{
		return IsFiniteEntry(e, out var _, out var _, out var _);
	}

	public static byte[] Pack(string worldInstanceId, long seq, float captureReal, byte gameSpeed, PositionEntry[] entries)
	{
		return Pack(worldInstanceId, seq, captureReal, gameSpeed, entries, out var _);
	}

	// packedCount позволяет вызывающему узнать, что упаковщик молча отбросил записи
	// (NaN/переполнение диапазона/кап ushort счётчика) — пакет, который отправитель
	// собирался пометить «полным», таким считаться не должен, если packedCount < entries.Length
	public static byte[] Pack(string worldInstanceId, long seq, float captureReal,
		byte gameSpeed, PositionEntry[] entries, out int packedCount)
	{
		ulong worldHash = Fnv1a(worldInstanceId);
		int packed = 0;
		for (int i = 0; i < entries.Length; i++)
		{
			if (IsFiniteEntry(entries[i]))
			{
				packed++;
			}
		}
		if (packed < entries.Length)
		{
			_droppedEntries += entries.Length - packed;
			if (_dropLogs++ % 200 == 0)
			{
				MpLog.Error($"PositionBinary.Pack: {entries.Length - packed} of {entries.Length} entries dropped (NaN/out of range) — "
					+ $"vehicles invisible on clients; total dropped {_droppedEntries}");
			}
		}
		// счётчик идёт в ushort: при 65536 записей он молча оборачивался в 0, и
		// получатель читал count=0, возвращал true — кадр засчитывался принятым, а все
		// машины в нём терялись до следующего full-refresh. Кап по ushort, лишние записи
		// не пишем, а packedCount отдаём уже по капу: усечённый кадр несёт меньше
		// записей, чем entries.Length — вызывающий не должен помечать его «полным»,
		// иначе хост вытеснит старые дельты хвостовых машин как «перекрытые снимком».
		if (packed > ushort.MaxValue)
		{
			packed = ushort.MaxValue;
		}
		packedCount = packed;
		using var stream = new MemoryStream(25 + packed * 48);
		var writer = new BinaryWriter(stream);
		writer.Write(Version);
		writer.Write(worldHash);
		writer.Write(seq);
		writer.Write(captureReal);
		writer.Write(gameSpeed);
		writer.Write((byte)0);
		writer.Write((ushort)packed);
		int written = 0;
		for (int i = 0; i < entries.Length; i++)
		{
			var position = entries[i];
			if (!IsFiniteEntry(position, out var frontPosQ, out var velQ, out var rearPosQ))
			{
				continue;
			}
			// сверх капа ushort заголовок столько записей не пропустит — не пишем
			if (written == packed)
			{
				break;
			}
			written++;
			byte flags = 0;
			if (position.Flipped)
			{
				flags |= 1;
			}
			if (position.Stopped)
			{
				flags |= 2;
			}
			if (position.HasStateStamp)
			{
				flags |= 4;
			}
			writer.Write(position.VehicleId);
			writer.Write(frontPosQ);
			writer.Write(velQ);
			writer.Write(flags);
			writer.Write(position.FrontAssetId);
			writer.Write((short)position.FrontX);
			writer.Write((short)position.FrontY);
			writer.Write((short)position.FrontZ);
			writer.Write(position.FrontRotation);
			writer.Write(position.FrontConnectionIndex);
			writer.Write(position.FrontShape);
			if (position.HasRear)
			{
				writer.Write((byte)1);
				writer.Write(rearPosQ);
				writer.Write(position.RearAssetId);
				writer.Write((short)position.RearX);
				writer.Write((short)position.RearY);
				writer.Write((short)position.RearZ);
				writer.Write(position.RearRotation);
				writer.Write(position.RearConnectionIndex);
				writer.Write(position.RearShape);
			}
			else
			{
				writer.Write((byte)0);
			}
		}
		return stream.ToArray();
	}

	/// <summary>Извлечь хеш мира из заголовка БЕЗ полной распаковки —
	/// для сброса seq при реконнекте к другому миру. Тип тот же, что пишет Pack
	/// и читает TryUnpack: raw ulong FNV-хеш.</summary>
	public static bool TryPeekWorldHash(byte[] data, out ulong worldHash)
	{
		worldHash = 0;
		try
		{
			if (data == null || data.Length < 9)
			{
				return false;
			}
			using var ms = new MemoryStream(data);
			using var br = new BinaryReader(ms);
			br.ReadByte();
			worldHash = br.ReadUInt64();
			return true;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("PositionBinary.TryPeekWorldHash", swallowed);
			return false;
		}
	}

	public static bool TryUnpack(byte[] data, string expectedWorldId, out long seq,
		out float captureReal, out byte gameSpeed, out PositionEntry[] entries)
	{
		seq = 0;
		captureReal = 0f;
		gameSpeed = 1;
		entries = null;
		try
		{
			using var input = new MemoryStream(data);
			var reader = new BinaryReader(input);
			if (reader.ReadByte() != Version)
			{
				return false;
			}
			ulong worldHash = reader.ReadUInt64();
			if (Fnv1a(expectedWorldId) != worldHash)
			{
				return false;
			}
			seq = reader.ReadInt64();
			captureReal = reader.ReadSingle();
			if (float.IsNaN(captureReal) || float.IsInfinity(captureReal))
			{
				return false;
			}
			gameSpeed = reader.ReadByte();
			reader.ReadByte();
			int count = reader.ReadUInt16();
			// квантованные int16 обратны к конечным float по построению — NaN/∞
			// здесь невозможны; валидация версии+хэша мира уже прошла
			entries = new PositionEntry[count];
			for (int i = 0; i < count; i++)
			{
				var position = new PositionEntry
				{
					VehicleId = reader.ReadInt32(),
					FrontPos = reader.ReadInt16() * PosDequant,
					Velocity = reader.ReadInt16() * VelDequant
				};
				byte flags = reader.ReadByte();
				position.Flipped = (flags & 1) != 0;
				position.Stopped = (flags & 2) != 0;
				position.HasStateStamp = (flags & 4) != 0;
				position.FrontAssetId = reader.ReadInt32();
				position.FrontX = reader.ReadInt16();
				position.FrontY = reader.ReadInt16();
				position.FrontZ = reader.ReadInt16();
				position.FrontRotation = reader.ReadByte();
				position.FrontConnectionIndex = reader.ReadByte();
				position.FrontShape = reader.ReadInt32();
				if (reader.ReadByte() == 1)
				{
					position.HasRear = true;
					position.RearPos = reader.ReadInt16() * PosDequant;
					position.RearAssetId = reader.ReadInt32();
					position.RearX = reader.ReadInt16();
					position.RearY = reader.ReadInt16();
					position.RearZ = reader.ReadInt16();
					position.RearRotation = reader.ReadByte();
					position.RearConnectionIndex = reader.ReadByte();
					position.RearShape = reader.ReadInt32();
				}
				entries[i] = position;
			}
			return true;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("PositionBinary.TryUnpack", swallowed);
			return false;
		}
	}

	// FNV-1a по байтам UTF-8: раньше ксорился только младший байт char — разные
	// не-ASCII символы с общим младшим байтом давали коллизии, незаметно ослабляя
	// детекцию чужого мира/рассинхрона. Для ASCII-входа (GUID "N") байты UTF-8
	// совпадают со значениями char, поэтому хеши существующих идентификаторов
	// не меняются.
	public static ulong Fnv1a(string s)
	{
		ulong hash = 14695981039346656037;
		if (string.IsNullOrEmpty(s))
		{
			return hash;
		}
		byte[] bytes = Encoding.UTF8.GetBytes(s);
		for (int i = 0; i < bytes.Length; i++)
		{
			hash ^= bytes[i];
			hash *= 1099511628211;
		}
		return hash;
	}
}
