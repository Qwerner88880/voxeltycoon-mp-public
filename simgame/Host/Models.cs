using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using SimGame.Engine;
using UnityEngine;
using UnityEngine.Rendering;
using VoxelTycoon;
using VoxelTycoon.AssetLoading.Handlers;

namespace SimGame;

// Модели зданий: игра при каждом запуске разбирает те же пятьсот файлов .obj и столько же описаний красок к ним. Здесь лежит готовый
// ответ: точки, раскраски одной модели (сетка у них общая), их границы и под какими именами игра их записала.
// Изменился файл (другая версия игры) — модель разбирается заново
internal static class Models
{
    private static readonly string Shelf = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models3");

    private static readonly MethodInfo Register = typeof(MeshVariantManager).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
        .Where(m => m.Name == "Register").OrderByDescending(m => m.GetParameters().Length).First();

    public static void Shorten(Harmony harmony, HarmonyMethod skip)
    {
        harmony.Patch(AccessTools.DeclaredMethod(typeof(ObjAssetHandler), "Import"), prefix: new HarmonyMethod(typeof(Models), nameof(Load)),
            postfix: new HarmonyMethod(typeof(Models), nameof(Save)), finalizer: new HarmonyMethod(typeof(Models), nameof(Done)));
        harmony.Patch(Register, prefix: new HarmonyMethod(typeof(Models), nameof(Note)));
        // общая картинка красок всех моделей: она нужна только видеокарте
        harmony.Patch(AccessTools.DeclaredMethod(typeof(VoxelTycoon.AssetLoading.DefaultPaletteCombineStrategy), "Combine"), prefix: skip);
    }

    private static string Place(string path)
    {
        ulong mark = 14695981039346656037;
        foreach (var file in new[] { new FileInfo(path), new FileInfo(path + ".meta") })
        {
            string about = file.Exists ? $"{file.FullName.ToLowerInvariant()}|{file.Length}|{file.LastWriteTimeUtc.Ticks}" : "нет";
            foreach (char c in about) mark = (mark ^ c) * 1099511628211;
        }
        return Path.Combine(Shelf, mark.ToString("x16"));
    }

    // что игра записала, пока разбирала модель: строки, сетки и признаки — в том порядке, в каком их принимает Register
    private static List<object[]> _notes;

    private static void Note(object[] __args) => _notes?.Add((object[])__args.Clone());

    // Пока соседняя партия переименовывает свой черновик, файл не открыть: тогда модель разбираем сами, как в первый раз
    private static byte[] Kept(string place)
    {
        if (!File.Exists(place)) return null;
        try
        {
            return File.ReadAllBytes(place);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static bool Load(VoxelTycoon.AssetLoading.AssetInfo assetInfo, ref object __result, out string __state)
    {
        string place = Place(assetInfo.FilePath);
        if (Kept(place) is not { } kept)
        {
            // разбор идёт по настоящим координатам красок: от них зависит, качает ли модель ветер, а от ветра — её границы
            __state = place;
            MeshBody.Full = true;
            _notes = new List<object[]>();
            return true;
        }
        __state = null;
        using var from = new BinaryReader(new MemoryStream(kept));
        var points = new Vector3[from.ReadInt32()];
        for (int i = 0; i < points.Length; i++) points[i] = new Vector3(from.ReadSingle(), from.ReadSingle(), from.ReadSingle());
        var corners = new int[from.ReadInt32()];
        for (int i = 0; i < corners.Length; i++) corners[i] = from.ReadInt32();
        var meshes = new Mesh[from.ReadInt32()];
        for (int i = 0; i < meshes.Length; i++)
        {
            var mesh = meshes[i] = new Mesh { name = from.ReadString() };
            var body = MeshBody.Of(mesh);
            if (points.Length > 0) body.Channels[VertexAttribute.Position] = points;
            body.Parts[0] = corners;
            for (int seen = from.ReadInt32(); seen > 0; seen--) body.Seen.Add((VertexAttribute)from.ReadInt32());
            body.Bounds = new Bounds(new Vector3(from.ReadSingle(), from.ReadSingle(), from.ReadSingle()), new Vector3(from.ReadSingle(), from.ReadSingle(), from.ReadSingle()));
        }
        var manager = LazyManager<MeshVariantManager>.Current;
        for (int calls = from.ReadInt32(); calls > 0; calls--)
        {
            var args = new object[from.ReadInt32()];
            for (int i = 0; i < args.Length; i++)
            {
                args[i] = from.ReadByte() switch { 0 => from.ReadString(), 1 => meshes[from.ReadInt32()], _ => from.ReadBoolean() };
            }
            Register.Invoke(manager, args);
        }
        __result = meshes[0];
        return false;
    }

    private static void Save(object __result, string __state)
    {
        if (__state == null || __result is not Mesh main) return;
        var meshes = new List<Mesh> { main };
        foreach (var made in _notes.SelectMany(n => n).OfType<Mesh>()) if (!meshes.Contains(made)) meshes.Add(made);
        var body = MeshBody.Of(main);
        // бывает и пустая модель: в ней нет ни одной точки
        var points = body.Channels.TryGetValue(VertexAttribute.Position, out var have) ? have as Vector3[] : Array.Empty<Vector3>();
        if (body.Parts.Count != 1 || points == null) return;
        var bytes = new MemoryStream();
        var into = new BinaryWriter(bytes);
        void Put(Vector3 value)
        {
            into.Write(value.x);
            into.Write(value.y);
            into.Write(value.z);
        }
        into.Write(points.Length);
        foreach (var point in points) Put(point);
        into.Write(body.Parts[0].Length);
        foreach (int corner in body.Parts[0]) into.Write(corner);
        into.Write(meshes.Count);
        foreach (var mesh in meshes)
        {
            var its = MeshBody.Of(mesh);
            into.Write(mesh.name);
            var seen = its.Seen.Concat(its.Channels.Keys).Where(c => c != VertexAttribute.Position).Distinct().ToList();
            into.Write(seen.Count);
            foreach (var channel in seen) into.Write((int)channel);
            Put(its.Bounds.center);
            Put(its.Bounds.size);
        }
        into.Write(_notes.Count);
        foreach (var args in _notes)
        {
            into.Write(args.Length);
            foreach (object arg in args)
            {
                switch (arg)
                {
                    case string text:
                        into.Write((byte)0);
                        into.Write(text);
                        break;
                    case Mesh mesh:
                        into.Write((byte)1);
                        into.Write(meshes.IndexOf(mesh));
                        break;
                    default:
                        into.Write((byte)2);
                        into.Write((bool)arg);
                        break;
                }
            }
        }
        Directory.CreateDirectory(Shelf);
        // соседний прогон мог начать тот же файл
        string draft = __state + "." + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(draft, bytes.ToArray());
        try
        {
            File.Move(draft, __state);
        }
        catch (IOException)
        {
            File.Delete(draft);
        }
    }

    private static void Done()
    {
        MeshBody.Full = false;
        _notes = null;
    }
}
