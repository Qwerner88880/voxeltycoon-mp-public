using System;

namespace SimGame.Engine;

// Чего нет в .NET Framework. Сама Unity считает так же: синус в double, потом округление
internal static class MathF
{
    public static float Sin(float x) => (float)Math.Sin(x);
    public static float Cos(float x) => (float)Math.Cos(x);
    public static float Tan(float x) => (float)Math.Tan(x);
    public static float Asin(float x) => (float)Math.Asin(x);
    public static float Acos(float x) => (float)Math.Acos(x);
    public static float Atan2(float y, float x) => (float)Math.Atan2(y, x);
    public static float Sqrt(float x) => (float)Math.Sqrt(x);
    public static float Pow(float x, float y) => (float)Math.Pow(x, y);
}

internal static class Half
{
    public static ushort Pack(float value)
    {
        int bits = BitConverter.ToInt32(BitConverter.GetBytes(value), 0);
        int sign = (bits >> 16) & 0x8000, exponent = ((bits >> 23) & 0xFF) - 112, mantissa = bits & 0x7FFFFF;
        if (exponent <= 0) return (ushort)(exponent < -10 ? sign : sign | ((mantissa | 0x800000) >> (14 - exponent)));
        return (ushort)(exponent >= 31 ? sign | 0x7C00 : sign | (exponent << 10) | (mantissa >> 13));
    }

    public static float Unpack(ushort value)
    {
        int sign = (value & 0x8000) << 16, exponent = (value >> 10) & 31, mantissa = value & 0x3FF;
        if (exponent == 0) return (sign == 0 ? 1f : -1f) * mantissa / 16777216f;
        int bits = sign | (exponent == 31 ? 0x7F800000 : (exponent + 112) << 23) | (mantissa << 13);
        return BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);
    }
}
