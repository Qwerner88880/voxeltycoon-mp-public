using System;

namespace VoxelTycoonMP.Net;

/// <summary>Бинарный пакет курсора игрока (13 байт вместо ~90 в JSON).
/// [0] магия, [1..2] id игрока (клиент→хост не доверяем: хост ставит по пиру),
/// [3..4] номер пакета (wrap), [5..10] x,y,z (int16), [11..12] скорость x,z (sbyte, 0.25 клетки/с).
/// Скорость нужна приёмнику для экстраполяции между редкими пакетами.</summary>
public static class CursorPacket
{
	public const byte Magic = 0xC7;

	public const int Length = 13;

	public const float VelocityUnit = 0.25f;

	public struct Data
	{
		public int PlayerId;

		public ushort Seq;

		public int X;

		public int Y;

		public int Z;

		public float Vx;

		public float Vz;
	}

	public static byte[] Pack(int playerId, ushort seq, int x, int y, int z, float vx, float vz)
	{
		if (x < short.MinValue || x > short.MaxValue
			|| y < short.MinValue || y > short.MaxValue
			|| z < short.MinValue || z > short.MaxValue
			|| playerId < 0 || playerId > ushort.MaxValue)
		{
			return null;
		}
		var bytes = new byte[Length];
		bytes[0] = Magic;
		bytes[1] = (byte)(playerId & 0xFF);
		bytes[2] = (byte)(playerId >> 8);
		bytes[3] = (byte)(seq & 0xFF);
		bytes[4] = (byte)(seq >> 8);
		PutShort(bytes, 5, x);
		PutShort(bytes, 7, y);
		PutShort(bytes, 9, z);
		bytes[11] = (byte)QuantizeVelocity(vx);
		bytes[12] = (byte)QuantizeVelocity(vz);
		return bytes;
	}

	public static bool TryUnpack(byte[] bytes, out Data data)
	{
		data = default;
		if (bytes == null || bytes.Length != Length || bytes[0] != Magic)
		{
			return false;
		}
		data.PlayerId = bytes[1] | (bytes[2] << 8);
		data.Seq = (ushort)(bytes[3] | (bytes[4] << 8));
		data.X = (short)(bytes[5] | (bytes[6] << 8));
		data.Y = (short)(bytes[7] | (bytes[8] << 8));
		data.Z = (short)(bytes[9] | (bytes[10] << 8));
		data.Vx = (sbyte)bytes[11] * VelocityUnit;
		data.Vz = (sbyte)bytes[12] * VelocityUnit;
		return true;
	}

	/// <summary>Новее ли пакет seq последнего принятого (с учётом переполнения ushort).</summary>
	public static bool IsNewer(ushort seq, ushort last)
	{
		ushort diff = (ushort)(seq - last);
		return diff != 0 && diff < 32768;
	}

	private static void PutShort(byte[] bytes, int offset, int value)
	{
		bytes[offset] = (byte)(value & 0xFF);
		bytes[offset + 1] = (byte)((value >> 8) & 0xFF);
	}

	private static sbyte QuantizeVelocity(float value)
	{
		if (float.IsNaN(value) || float.IsInfinity(value))
		{
			return 0;
		}
		int quantized = (int)Math.Round(value / VelocityUnit);
		return (sbyte)Math.Max(-127, Math.Min(127, quantized));
	}
}
