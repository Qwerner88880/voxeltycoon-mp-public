using System.IO;
using System.Text;

namespace VoxelTycoonMP.Net;

/// <summary>Бинарный формат батча груза (аналог PositionBinary для конвейеров):
/// без JSON-обёртки и строковых аллокаций на каждый спавн. Запись спавна ~50Б
/// против ~110–140Б в JSON, декод сразу в массивы NetMessage — тот же путь
/// применения, что и у JSON-батча (перехват сверщиком включён).</summary>
public static class CargoBatchBinary
{
	private const byte Version = 1;

	private const int MaxKeyLength = 255;

	public sealed class SpawnEntry
	{
		public int SeqId;

		public int ItemId;

		public float Position;

		public TrackRefDto Connection;

		public string SegmentKey;

		public long Rev;
	}

	public sealed class DespawnEntry
	{
		public int SeqId;

		public string SegmentKey;

		public long Rev;
	}

	public static bool CanPack(SpawnEntry[] spawns, DespawnEntry[] despawns)
	{
		int spawnCount = spawns?.Length ?? 0;
		for (int i = 0; i < spawnCount; i++)
		{
			// null-запись отсекаем и здесь: раньше CanPack её пропускал, а Pack падал NRE
			if (spawns[i] == null || !KeyFits(spawns[i].SegmentKey) || !ConnectionFits(spawns[i].Connection))
			{
				return false;
			}
		}
		int despawnCount = despawns?.Length ?? 0;
		for (int i = 0; i < despawnCount; i++)
		{
			if (despawns[i] == null || !KeyFits(despawns[i].SegmentKey))
			{
				return false;
			}
		}
		return spawnCount <= 65535 && despawnCount <= 65535;
	}

	// префикс ключа в пакете — байтовая длина UTF-8: лимит тоже считаем в байтах,
	// иначе не-ASCII ключ (128 кириллических символов = 256Б) проходит проверку
	// по символам, а (byte)256 на упаковке молча обнуляет префикс и разъезжается поток
	private static bool KeyFits(string key)
	{
		return key != null && Encoding.UTF8.GetByteCount(key) <= MaxKeyLength;
	}

	// Rotation/ConnectionIndex пишутся в пакет по одному байту, а в TrackRefDto это int:
	// значение вне 0..255 при (byte)-касте молча заворачивалось, и клиент привязывал бы
	// груз к чужому соединению — тот же класс бага, что и байтовый префикс ключа выше.
	// null-Connection отсекаем заодно: Pack по контракту зовётся только после CanPack
	private static bool ConnectionFits(TrackRefDto connection)
	{
		return connection != null
			&& connection.Rotation is >= byte.MinValue and <= byte.MaxValue
			&& connection.ConnectionIndex is >= byte.MinValue and <= byte.MaxValue;
	}

	public static byte[] Pack(SpawnEntry[] spawns, DespawnEntry[] despawns)
	{
		int spawnCount = spawns?.Length ?? 0;
		int despawnCount = despawns?.Length ?? 0;
		using var stream = new MemoryStream(16 + spawnCount * 52 + despawnCount * 20);
		var writer = new BinaryWriter(stream);
		writer.Write(Version);
		writer.Write((ushort)spawnCount);
		for (int i = 0; i < spawnCount; i++)
		{
			var spawn = spawns[i];
			writer.Write(spawn.SeqId);
			writer.Write(spawn.ItemId);
			writer.Write(spawn.Position);
			writer.Write(spawn.Connection.AssetId);
			writer.Write(spawn.Connection.X);
			writer.Write(spawn.Connection.Y);
			writer.Write(spawn.Connection.Z);
			writer.Write((byte)spawn.Connection.Rotation);
			writer.Write((byte)spawn.Connection.ConnectionIndex);
			WriteKey(writer, spawn.SegmentKey);
			writer.Write(spawn.Rev);
		}
		writer.Write((ushort)despawnCount);
		for (int i = 0; i < despawnCount; i++)
		{
			var despawn = despawns[i];
			writer.Write(despawn.SeqId);
			WriteKey(writer, despawn.SegmentKey);
			writer.Write(despawn.Rev);
		}
		return stream.ToArray();
	}

	private static void WriteKey(BinaryWriter w, string key)
	{
		byte[] bytes = Encoding.UTF8.GetBytes(key ?? "");
		w.Write((byte)bytes.Length);
		w.Write(bytes);
	}

	public static bool TryUnpack(byte[] data, out SpawnEntry[] spawns, out DespawnEntry[] despawns)
	{
		spawns = null;
		despawns = null;
		try
		{
			using var input = new MemoryStream(data);
			var reader = new BinaryReader(input);
			if (reader.ReadByte() != Version)
			{
				return false;
			}
			int spawnCount = reader.ReadUInt16();
			spawns = new SpawnEntry[spawnCount];
			for (int i = 0; i < spawnCount; i++)
			{
				spawns[i] = new SpawnEntry
				{
					SeqId = reader.ReadInt32(),
					ItemId = reader.ReadInt32(),
					Position = reader.ReadSingle(),
					Connection = new TrackRefDto
					{
						AssetId = reader.ReadInt32(),
						X = reader.ReadInt32(),
						Y = reader.ReadInt32(),
						Z = reader.ReadInt32(),
						Rotation = reader.ReadByte(),
						ConnectionIndex = reader.ReadByte()
					},
					SegmentKey = ReadKey(reader),
					Rev = reader.ReadInt64()
				};
			}
			int despawnCount = reader.ReadUInt16();
			despawns = new DespawnEntry[despawnCount];
			for (int i = 0; i < despawnCount; i++)
			{
				despawns[i] = new DespawnEntry
				{
					SeqId = reader.ReadInt32(),
					SegmentKey = ReadKey(reader),
					Rev = reader.ReadInt64()
				};
			}
			return true;
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("CargoBatchBinary.TryUnpack", swallowed);
			return false;
		}
	}

	private static string ReadKey(BinaryReader r)
	{
		int count = r.ReadByte();
		return Encoding.UTF8.GetString(r.ReadBytes(count));
	}
}
