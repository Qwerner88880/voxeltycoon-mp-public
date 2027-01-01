using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace SimGame;

// Разобранные модели зданий: игра при каждом запуске читает те же пятьсот текстовых файлов .obj, здесь — один готовый.
// Изменился файл (другая версия игры) — модель разбирается заново
internal static class Models
{
    private static readonly string Shelf = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models");

    private static string Place(string path)
    {
        var file = new FileInfo(path);
        ulong mark = 14695981039346656037;
        foreach (char c in $"{file.FullName.ToLowerInvariant()}|{file.Length}|{file.LastWriteTimeUtc.Ticks}") mark = (mark ^ c) * 1099511628211;
        return Path.Combine(Shelf, mark.ToString("x16"));
    }

    public static bool Load(string path, ref Mesh __result, out bool __state)
    {
        __state = false;
        string place = Place(path);
        if (!File.Exists(place)) return true;
        byte[] bytes = File.ReadAllBytes(place);
        int at = 0;
        __result = new Mesh { vertices = Take<Vector3>(bytes, ref at, 3), uv = Take<Vector2>(bytes, ref at, 2), normals = Take<Vector3>(bytes, ref at, 3), triangles = Take<int>(bytes, ref at, 1) };
        __state = true;
        return false;
    }

    public static void Save(string path, Mesh __result, bool __state)
    {
        if (__state || __result == null) return;
        Directory.CreateDirectory(Shelf);
        var bytes = new List<byte>();
        Put(bytes, __result.vertices, 3);
        Put(bytes, __result.uv, 2);
        Put(bytes, __result.normals, 3);
        Put(bytes, __result.triangles, 1);
        // соседний прогон мог начать тот же файл
        string place = Place(path), draft = place + "." + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(draft, bytes.ToArray());
        try
        {
            File.Move(draft, place);
        }
        catch (IOException)
        {
            File.Delete(draft);
        }
    }

    private static unsafe T[] Take<T>(byte[] bytes, ref int at, int width) where T : unmanaged
    {
        var items = new T[BitConverter.ToInt32(bytes, at)];
        at += 4;
        int size = items.Length * width * 4;
        if (size > 0) fixed (T* to = items) System.Runtime.InteropServices.Marshal.Copy(bytes, at, (IntPtr)to, size);
        at += size;
        return items;
    }

    private static unsafe void Put<T>(List<byte> bytes, T[] items, int width) where T : unmanaged
    {
        bytes.AddRange(BitConverter.GetBytes(items.Length));
        if (items.Length == 0) return;
        var part = new byte[items.Length * width * 4];
        fixed (T* from = items) System.Runtime.InteropServices.Marshal.Copy((IntPtr)from, part, 0, part.Length);
        bytes.AddRange(part);
    }
}
