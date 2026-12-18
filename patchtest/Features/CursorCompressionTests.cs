using System;
using System.Linq;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Бинарный пакет курсора (CursorPacket) и сжатие JSON-кадров (FrameCompression).
internal static class CursorCompressionTests
{
    private static int _failed;

    public static int Run()
    {
        _failed = 0;

        // Курсор: бинарный пакет 13 байт, скорость, wrap номера, границы
        byte[] cur = CursorPacket.Pack(5, 65535, -120, 30, 4000, 7.5f, -3.25f);
        bool curOk = CursorPacket.TryUnpack(cur, out var curBack);
        Check("cursor packet is 13 bytes", cur != null && cur.Length == 13);
        Check("cursor packet round-trip (id/seq/xyz/velocity)",
            curOk && curBack.PlayerId == 5 && curBack.Seq == 65535 && curBack.X == -120 && curBack.Y == 30
            && curBack.Z == 4000 && curBack.Vx == 7.5f && curBack.Vz == -3.25f);
        Check("cursor velocity is clamped to sbyte range",
            CursorPacket.TryUnpack(CursorPacket.Pack(1, 1, 0, 0, 0, 1000f, -1000f), out var fast) && fast.Vx == 127 * 0.25f && fast.Vz == -127 * 0.25f);
        Check("cursor packet out of int16 range is not packed", CursorPacket.Pack(1, 1, 40000, 0, 0, 0f, 0f) == null);
        Check("cursor wrong magic/length rejected",
            !CursorPacket.TryUnpack(new byte[13], out _) && !CursorPacket.TryUnpack(new byte[12], out _) && !CursorPacket.TryUnpack(null, out _));
        Check("cursor seq order survives ushort wrap",
            CursorPacket.IsNewer(0, 65535) && CursorPacket.IsNewer(10, 5) && !CursorPacket.IsNewer(5, 10) && !CursorPacket.IsNewer(7, 7));

        // Сжатие JSON-кадров: round-trip, порог, несжимаемое не трогаем
        string bigJson = "{\"Type\":\"StatsSync\",\"StatsJson\":\"" + string.Concat(Enumerable.Repeat("{\\\"CityId\\\":12,\\\"Pop\\\":340}", 400)) + "\"}";
        byte[] bigBytes = System.Text.Encoding.UTF8.GetBytes(bigJson);
        bool zOk = FrameCompression.TryCompress(bigBytes, out var zPacked);
        bool zBack = zOk && FrameCompression.TryDecompress(zPacked, out var zRaw) && zRaw.SequenceEqual(bigBytes);
        Check("compression: repetitive JSON shrinks >5x and round-trips (" + bigBytes.Length + "->" + (zPacked?.Length ?? 0) + ")",
            zOk && zBack && zPacked.Length * 5 < bigBytes.Length);
        Check("compression: small frame is left as is", !FrameCompression.TryCompress(new byte[100], out _));
        var noise = new byte[2000];
        new Random(7).NextBytes(noise);
        Check("compression: incompressible data is left as is", !FrameCompression.TryCompress(noise, out _));
        Check("compression: garbage does not decompress", !FrameCompression.TryDecompress(new byte[] { 1, 2, 3, 4, 5 }, out _));

        Console.WriteLine(_failed == 0 ? "CURSOR: ALL OK" : $"CURSOR: {_failed} FAILED");
        return _failed == 0 ? 0 : 1;
    }

    private static void Check(string name, bool passed)
    {
        Console.WriteLine((passed ? "PASS " : "FAIL ") + name);
        if (!passed) _failed++;
    }
}
