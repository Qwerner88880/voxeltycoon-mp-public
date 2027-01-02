using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace SimGame.Engine;

public static class Assets
{
    private static readonly Dictionary<string, Shader> Shaders = new();
    private static readonly Dictionary<string, int> Ids = new();

    public static Shader Shader(string name)
    {
        if (Shaders.TryGetValue(name, out var found)) return found;
        var shader = (Shader)FormatterServices.GetUninitializedObject(typeof(Shader));
        Body.Attach(shader, new Body { Name = name });
        return Shaders[name] = shader;
    }

    public static int Id(string name)
    {
        lock (Ids)
        {
            if (!Ids.TryGetValue(name, out int id)) Ids[name] = id = Ids.Count + 1;
            return id;
        }
    }
}

public sealed class MeshBody : Body
{
    // Точки настоящие: по ним идут лучи и касания. Нормали, цвета и координаты картинок видны только на экране, а весили
    // четверть памяти стороны, поэтому помним лишь, что они есть (Seen); прочитавший получит нули, а нормаль — вверх
    public Dictionary<VertexAttribute, Array> Channels = new();
    public HashSet<VertexAttribute> Seen = new();
    // пока модель разбирается впервые (Models), помним всё: игра смотрит на координаты её красок
    public static bool Full;
    // сами списки точек и углов после записи не меняются, поэтому у копий сетки они общие
    public List<int[]> Parts = new() { Array.Empty<int>() };
    // границы нужны не всякой сетке: меряем, когда спросили
    private Bounds _bounds;
    private bool _stale;

    public Bounds Bounds
    {
        get
        {
            if (_stale) Measured();
            return _bounds;
        }
        set
        {
            _bounds = value;
            _stale = false;
        }
    }

    public int Extra;

    // Сетка, которую посчитают, когда спросят: до тех пор известно только, над какой землёй она лежит (Ground)
    public Action Later;
    public Bounds Ground;

    public int Count => Channels.TryGetValue(VertexAttribute.Position, out var points) ? points.Length : Extra;

    public override Body Copy()
    {
        var copy = (MeshBody)base.Copy();
        copy.Channels = new Dictionary<VertexAttribute, Array>(Channels);
        copy.Seen = new HashSet<VertexAttribute>(Seen);
        copy.Parts = new List<int[]>(Parts);
        return copy;
    }

    public static MeshBody Of(Mesh mesh)
    {
        var body = (MeshBody)Body.Of(mesh);
        if (body.Later is { } fill)
        {
            body.Later = null;
            fill();
        }
        return body;
    }

    public static void Put(Mesh mesh, Bounds ground, Action fill)
    {
        MeshStub.ClearImpl(mesh, true);
        var body = (MeshBody)Body.Of(mesh);
        (body.Ground, body.Later) = (ground, fill);
    }

    public void Measure() => _stale = true;

    private void Measured()
    {
        _stale = false;
        if (!Channels.TryGetValue(VertexAttribute.Position, out var array) || array is not Vector3[] { Length: > 0 } points)
        {
            _bounds = default;
            return;
        }
        Vector3 min = points[0], max = points[0];
        for (int i = 1; i < points.Length; i++)
        {
            ref var point = ref points[i];
            if (point.x < min.x) min.x = point.x;
            if (point.y < min.y) min.y = point.y;
            if (point.z < min.z) min.z = point.z;
            if (point.x > max.x) max.x = point.x;
            if (point.y > max.y) max.y = point.y;
            if (point.z > max.z) max.z = point.z;
        }
        _bounds.SetMinMax(min, max);
    }
}

[StandsFor("UnityEngine.Mesh")]
public static class MeshStub
{
    public static void Internal_Create(Mesh mono) => Body.Attach(mono, new MeshBody());

    public static bool get_isReadable(Mesh self) => true;

    public static bool get_canAccess(Mesh self) => true;

    public static int get_vertexCount(Mesh self) => MeshBody.Of(self).Count;

    public static int get_subMeshCount(Mesh self) => MeshBody.Of(self).Parts.Count;

    public static void set_subMeshCount(Mesh self, int value)
    {
        var parts = MeshBody.Of(self).Parts;
        while (parts.Count > value) parts.RemoveAt(parts.Count - 1);
        while (parts.Count < value) parts.Add(Array.Empty<int>());
    }

    public static bool HasVertexAttribute(Mesh self, VertexAttribute attr) => MeshBody.Of(self) is var body && (body.Channels.ContainsKey(attr) || body.Seen.Contains(attr));

    public static Bounds get_bounds(Mesh self) => MeshBody.Of(self).Bounds;

    public static void set_bounds(Mesh self, Bounds value) => MeshBody.Of(self).Bounds = value;

    public static void ClearImpl(Mesh self, bool keepVertexLayout)
    {
        var body = (MeshBody)Body.Of(self);
        body.Later = null;
        body.Channels.Clear();
        body.Seen.Clear();
        body.Parts = new List<int[]> { Array.Empty<int>() };
        body.Bounds = default;
        body.Extra = 0;
    }

    public static void RecalculateBoundsImpl(Mesh self, MeshUpdateFlags flags) => MeshBody.Of(self).Measure();

    public static void SetArrayForChannelImpl(Mesh self, VertexAttribute channel, VertexAttributeFormat format, int dim, Array values, int arraySize, int valuesStart, int valuesCount, MeshUpdateFlags flags)
    {
        var body = MeshBody.Of(self);
        if (values == null || valuesCount == 0)
        {
            body.Channels.Remove(channel);
            body.Seen.Remove(channel);
            return;
        }
        if (channel != VertexAttribute.Position && !MeshBody.Full)
        {
            body.Seen.Add(channel);
            return;
        }
        var copy = values is Vector3[] ? new Vector3[valuesCount] : Array.CreateInstance(values.GetType().GetElementType()!, valuesCount);
        Array.Copy(values, valuesStart, copy, 0, valuesCount);
        if (channel == VertexAttribute.Position && body.Count != valuesCount)
        {
            body.Seen.Clear();
            foreach (var other in body.Channels.Keys.ToArray()) if (body.Channels[other].Length != valuesCount) body.Channels.Remove(other);
        }
        body.Channels[channel] = copy;
        if (channel == VertexAttribute.Position) body.Measure();
    }

    public static Array GetAllocArrayFromChannelImpl(Mesh self, VertexAttribute channel, VertexAttributeFormat format, int dim)
    {
        var body = MeshBody.Of(self);
        var wanted = channel == VertexAttribute.Color
            ? format == VertexAttributeFormat.UNorm8 ? typeof(Color32) : typeof(Color)
            : dim switch { 1 => typeof(float), 2 => typeof(Vector2), 3 => typeof(Vector3), _ => typeof(Vector4) };
        if (!body.Channels.TryGetValue(channel, out var have)) 
        {
            var blank = Array.CreateInstance(wanted, body.Seen.Contains(channel) ? body.Count : 0);
            if (channel == VertexAttribute.Normal && blank is Vector3[] up) for (int i = 0; i < up.Length; i++) up[i] = Vector3.up;
            return blank;
        }
        var result = Array.CreateInstance(wanted, have.Length);
        Convert(have, result);
        return result;
    }

    public static void GetArrayFromChannelImpl(Mesh self, VertexAttribute channel, VertexAttributeFormat format, int dim, Array values)
    {
        var body = MeshBody.Of(self);
        if (body.Channels.TryGetValue(channel, out var have)) Convert(have, values);
        else if (body.Seen.Contains(channel)) Array.Clear(values, 0, Math.Min(body.Count, values.Length));
    }

    private static void Convert(Array from, Array to)
    {
        int count = Math.Min(from.Length, to.Length);
        if (from.GetType() == to.GetType())
        {
            Array.Copy(from, to, count);
            return;
        }
        for (int i = 0; i < count; i++)
        {
            object value = from.GetValue(i);
            var v = value switch
            {
                Vector2 a => new Vector4(a.x, a.y),
                Vector3 a => new Vector4(a.x, a.y, a.z),
                Vector4 a => a,
                Color a => new Vector4(a.r, a.g, a.b, a.a),
                Color32 a => (Vector4)(Color)a,
                float a => new Vector4(a, 0f),
                _ => default,
            };
            switch (to)
            {
                case Vector2[] t: t[i] = new Vector2(v.x, v.y); break;
                case Vector3[] t: t[i] = new Vector3(v.x, v.y, v.z); break;
                case Vector4[] t: t[i] = v; break;
                case Color[] t: t[i] = new Color(v.x, v.y, v.z, v.w); break;
                case Color32[] t: t[i] = new Color(v.x, v.y, v.z, v.w); break;
                case float[] t: t[i] = v.x; break;
            }
        }
    }

    public static void SetIndicesImpl(Mesh self, int submesh, MeshTopology topology, IndexFormat indicesFormat, Array indices, int arrayStart, int arraySize, bool calculateBounds, int baseVertex)
    {
        var body = MeshBody.Of(self);
        // -1 — вся сетка одним куском
        if (submesh < 0)
        {
            submesh = 0;
            body.Parts.Clear();
        }
        while (body.Parts.Count <= submesh) body.Parts.Add(Array.Empty<int>());
        if (indices is int[] all && baseVertex == 0 && Squares(all, arrayStart, arraySize))
        {
            body.Parts[submesh] = Shared(arraySize);
            if (calculateBounds) body.Measure();
            return;
        }
        var copy = new int[indices == null ? 0 : arraySize];
        if (indices is int[] && baseVertex == 0) Array.Copy(indices, arrayStart, copy, 0, copy.Length);
        else for (int i = 0; i < copy.Length; i++) copy[i] = baseVertex + (indices is int[] ints ? ints[arrayStart + i] : ((ushort[])indices)[arrayStart + i]);
        body.Parts[submesh] = copy;
        if (calculateBounds) body.Measure();
    }

    // Земля сложена из квадратов, и углы у них всегда по одному порядку: 0 1 2 0 2 3, 4 5 6 4 6 7… Одного списка хватает всем
    private static readonly int[] Square = { 0, 1, 2, 0, 2, 3 };
    private static readonly Dictionary<int, int[]> Lists = new();

    private static bool Squares(int[] corners, int start, int count)
    {
        if (count == 0 || count % 6 != 0) return false;
        for (int i = 0, first = 0; i < count; i += 6, first += 4)
        {
            for (int j = 0; j < 6; j++) if (corners[start + i + j] != first + Square[j]) return false;
        }
        return true;
    }

    private static int[] Shared(int count)
    {
        if (Lists.TryGetValue(count, out var list)) return list;
        list = new int[count];
        for (int i = 0; i < count; i++) list[i] = i / 6 * 4 + Square[i % 6];
        return Lists[count] = list;
    }

    public static int[] GetTrianglesImpl(Mesh self, int submesh, bool applyBaseVertex) => submesh < 0 ? MeshBody.Of(self).Parts.SelectMany(p => p).ToArray() : (int[])MeshBody.Of(self).Parts[submesh].Clone();

    public static int[] GetIndicesImpl(Mesh self, int submesh, bool applyBaseVertex) => GetTrianglesImpl(self, submesh, applyBaseVertex);

    public static void GetTrianglesNonAllocImpl(Mesh self, int[] values, int submesh, bool applyBaseVertex) => MeshBody.Of(self).Parts[submesh].CopyTo(values, 0);

    public static uint GetTrianglesCountImpl(Mesh self, int submesh) => (uint)MeshBody.Of(self).Parts[submesh].Length / 3;

    public static uint GetIndexCountImpl(Mesh self, int submesh) => (uint)MeshBody.Of(self).Parts[submesh].Length;

    public static void RecalculateNormalsImpl(Mesh self, MeshUpdateFlags flags) => MeshBody.Of(self).Seen.Add(VertexAttribute.Normal);

    public static void CombineMeshesImpl(Mesh self, CombineInstance[] combine, bool mergeSubMeshes, bool useMatrices, bool hasLightmapData)
    {
        var points = new List<Vector3>();
        var parts = new List<int[]>();
        foreach (var item in combine)
        {
            if (item.mesh == null) continue;
            var from = MeshBody.Of(item.mesh);
            int start = points.Count;
            var vertices = item.mesh.vertices;
            points.AddRange(useMatrices ? vertices.Select(v => item.transform.MultiplyPoint3x4(v)) : vertices);
            parts.Add(from.Parts[Math.Min(item.subMeshIndex, from.Parts.Count - 1)].Select(i => i + start).ToArray());
        }
        var body = MeshBody.Of(self);
        body.Channels = new Dictionary<VertexAttribute, Array> { [VertexAttribute.Position] = points.ToArray() };
        body.Seen = new HashSet<VertexAttribute> { VertexAttribute.Normal, VertexAttribute.Color, VertexAttribute.TexCoord0 };
        body.Parts = mergeSubMeshes ? new List<int[]> { parts.SelectMany(p => p).ToArray() } : parts;
        body.Measure();
    }
}

[StandsFor("UnityEngine.MeshFilter")]
public static class MeshFilterStub
{
    public static Mesh get_sharedMesh(MeshFilter self) => Body.Of(self).Get<Mesh>("mesh");

    public static void set_sharedMesh(MeshFilter self, Mesh value) => Body.Of(self).Set("mesh", value);

    public static Mesh get_mesh(MeshFilter self) => get_sharedMesh(self) ?? Put(self);

    public static void set_mesh(MeshFilter self, Mesh value) => set_sharedMesh(self, value);

    private static Mesh Put(MeshFilter self)
    {
        var mesh = new Mesh();
        set_sharedMesh(self, mesh);
        return mesh;
    }
}

[StandsFor("UnityEngine.Renderer")]
public static class RendererStub
{
    private static Material[] Of(Renderer self) => Body.Of(self).Get("materials", Array.Empty<Material>());

    public static bool get_enabled(Renderer self) => ((Part)Body.Of(self)).Enabled;

    public static void set_enabled(Renderer self, bool value) => ((Part)Body.Of(self)).Enabled = value;

    public static Material GetSharedMaterial(Renderer self)
    {
        // материал частиц из файла игры не читаем, а его копию она делает
        if (self is ParticleSystemRenderer && Of(self).Length == 0) SetMaterial(self, new Material(Shader.Find("Particles")));
        return Of(self).FirstOrDefault();
    }

    public static Material GetMaterial(Renderer self) => Of(self).FirstOrDefault();

    public static void SetMaterial(Renderer self, Material m)
    {
        // игра ставит рельсам тот же цвет каждый кадр
        if (Body.Of(self).Get<Material[]>("materials") is { Length: 1 } same && ReferenceEquals(same[0], m)) return;
        Body.Of(self).Set("materials", new[] { m });
    }

    public static int GetMaterialCount(Renderer self) => Of(self).Length;

    public static Material[] GetSharedMaterialArray(Renderer self) => (Material[])Of(self).Clone();

    public static Material[] GetMaterialArray(Renderer self) => (Material[])Of(self).Clone();

    public static void SetMaterialArray(Renderer self, Material[] m, int length) => Body.Of(self).Set("materials", m.Take(length).ToArray());

    public static void CopySharedMaterialArray(Renderer self, Material[] m) => Of(self).CopyTo(m, 0);

    public static Bounds get_bounds(Renderer self)
    {
        var mesh = World.Find(Node.Of(self), typeof(MeshFilter)) is MeshFilter filter ? MeshFilterStub.get_sharedMesh(filter) : null;
        var place = Node.Of(self).Place;
        if (mesh is null || !Body.Alive(mesh)) return new Bounds(place.WorldPosition, Vector3.zero);
        var local = MeshBody.Of(mesh).Bounds;
        var result = new Bounds(place.ToWorld(local.center), Vector3.zero);
        for (int i = 0; i < 8; i++) result.Encapsulate(place.ToWorld(local.center + Vector3.Scale(local.extents, new Vector3((i & 1) * 2 - 1, (i & 2) - 1, (i & 4) / 2 - 1))));
        return result;
    }

    public static Matrix4x4 get_localToWorldMatrix(Renderer self) => TransformStub.get_localToWorldMatrix(Node.Of(self).Place.Transform);
}

[StandsFor("UnityEngine.Material")]
public static class MaterialStub
{
    public static void CreateWithShader(Material self, Shader shader) => Body.Attach(self, new Body()).Set("shader", shader);

    public static void CreateWithMaterial(Material self, Material source) => Body.Attach(self, Body.Of(source).Copy());

    public static Shader get_shader(Material self) => Body.Of(self).Get<Shader>("shader");

    public static void set_shader(Material self, Shader value) => Body.Of(self).Set("shader", value);

    public static bool HasProperty(Material self, int nameID) => true;

    public static bool HasFloatImpl(Material self, int name) => true;

    // имя свойства с приставкой вида: меняют их каждый кадр, поэтому строка делается один раз
    private static readonly Dictionary<(char, int), string> Keys = new();

    private static string Key(char kind, int name) => Keys.TryGetValue((kind, name), out string key) ? key : Keys[(kind, name)] = kind.ToString() + name;

    public static void SetFloatImpl(Material self, int name, float value)
    {
        if (!Body.Of(self).Get(Key('f', name), float.NaN).Equals(value)) Body.Of(self).Set(Key('f', name), value);
    }

    public static float GetFloatImpl(Material self, int name) => Body.Of(self).Get<float>(Key('f', name));

    public static void SetColorImpl(Material self, int name, Color value) => Body.Of(self).Set(Key('c', name), value);

    public static Color GetColorImpl(Material self, int name) => Body.Of(self).Get(Key('c', name), Color.white);

    public static void SetTextureImpl(Material self, int name, Texture value) => Body.Of(self).Set(Key('t', name), value);

    public static Texture GetTextureImpl(Material self, int name) => Body.Of(self).Get<Texture>(Key('t', name));

    public static void CopyPropertiesFromMaterial(Material self, Material mat)
    {
        foreach (var pair in Body.Of(mat).Values ?? new Bag()) if (pair.Key != "shader") Body.Of(self).Set(pair.Key, pair.Value);
    }

    public static int ComputeCRC(Material self) => Body.Of(self).Id;
}

[StandsFor("UnityEngine.Shader")]
public static class ShaderStub
{
    public static int PropertyToID(string name) => Assets.Id(name);

    public static int TagToID(string name) => Assets.Id(name);

    public static bool get_isSupported(Shader self) => true;
}

[StandsFor("UnityEngine.MaterialPropertyBlock")]
public static class PropertyBlockStub
{
    public static IntPtr CreateImpl() => (IntPtr)1;
}

[StandsFor("UnityEngine.RectOffset")]
public static class RectOffsetStub
{
    private sealed class Sides
    {
        public int Left, Right, Top, Bottom;
    }

    private static readonly ConditionalWeakTable<RectOffset, Sides> All = new();

    public static IntPtr InternalCreate() => (IntPtr)1;
    public static int get_left(RectOffset self) => All.GetOrCreateValue(self).Left;
    public static void set_left(RectOffset self, int value) => All.GetOrCreateValue(self).Left = value;
    public static int get_right(RectOffset self) => All.GetOrCreateValue(self).Right;
    public static void set_right(RectOffset self, int value) => All.GetOrCreateValue(self).Right = value;
    public static int get_top(RectOffset self) => All.GetOrCreateValue(self).Top;
    public static void set_top(RectOffset self, int value) => All.GetOrCreateValue(self).Top = value;
    public static int get_bottom(RectOffset self) => All.GetOrCreateValue(self).Bottom;
    public static void set_bottom(RectOffset self, int value) => All.GetOrCreateValue(self).Bottom = value;
    public static int get_horizontal(RectOffset self) => get_left(self) + get_right(self);
    public static int get_vertical(RectOffset self) => get_top(self) + get_bottom(self);
}

[StandsFor("UnityEngine.Gradient")]
public static class GradientStub
{
    private sealed class Keys
    {
        public GradientColorKey[] Colors = { new(Color.white, 0f), new(Color.white, 1f) };
        public GradientAlphaKey[] Alphas = { new(1f, 0f), new(1f, 1f) };
    }

    private static readonly ConditionalWeakTable<Gradient, Keys> All = new();

    public static IntPtr Init() => (IntPtr)1;

    public static void set_colorKeys(Gradient self, GradientColorKey[] value) => All.GetOrCreateValue(self).Colors = value;

    public static GradientColorKey[] get_colorKeys(Gradient self) => All.GetOrCreateValue(self).Colors;

    public static void set_alphaKeys(Gradient self, GradientAlphaKey[] value) => All.GetOrCreateValue(self).Alphas = value;

    public static GradientAlphaKey[] get_alphaKeys(Gradient self) => All.GetOrCreateValue(self).Alphas;

    public static void SetKeys(Gradient self, GradientColorKey[] colorKeys, GradientAlphaKey[] alphaKeys)
    {
        set_colorKeys(self, colorKeys);
        set_alphaKeys(self, alphaKeys);
    }

    public static Color Evaluate(Gradient self, float time)
    {
        var keys = All.GetOrCreateValue(self);
        var color = Color.white;
        for (int i = 0; i < keys.Colors.Length; i++)
        {
            if (i > 0 && keys.Colors[i].time >= time)
            {
                color = Color.Lerp(keys.Colors[i - 1].color, keys.Colors[i].color, Mathf.InverseLerp(keys.Colors[i - 1].time, keys.Colors[i].time, time));
                break;
            }
            color = keys.Colors[i].color;
        }
        for (int i = 0; i < keys.Alphas.Length; i++)
        {
            if (i > 0 && keys.Alphas[i].time >= time)
            {
                color.a = Mathf.Lerp(keys.Alphas[i - 1].alpha, keys.Alphas[i].alpha, Mathf.InverseLerp(keys.Alphas[i - 1].time, keys.Alphas[i].time, time));
                break;
            }
            color.a = keys.Alphas[i].alpha;
        }
        return color;
    }
}

[StandsFor("UnityEngine.Texture")]
public static class TextureStub
{
    public static int GetDataWidth(Texture self) => Body.Of(self).Get("w", 4);

    public static int GetDataHeight(Texture self) => Body.Of(self).Get("h", 4);

    public static bool get_isReadable(Texture self) => true;

    public static int get_mipmapCount(Texture self) => 1;
}

[StandsFor("UnityEngine.Texture2D")]
public static class Texture2DStub
{
    private static Texture2D _white;

    public static bool Internal_CreateImpl(Texture2D mono, int w, int h, int mipCount, GraphicsFormat format, TextureColorSpace colorSpace, TextureCreationFlags flags, IntPtr nativeTex, bool ignoreMipmapLimit, string mipmapLimitGroupName)
    {
        var body = Body.Attach(mono, new Body());
        body.Set("w", w);
        body.Set("h", h);
        body.Set("bytes", Bytes(format.ToString()));
        return true;
    }

    // сколько байтов на точку: имя формата перечисляет каналы с числом битов
    internal static int Bytes(string format)
    {
        int bits = 0;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(format.Split('_')[0], @"[RGBAE](\d+)")) bits += int.Parse(m.Groups[1].Value);
        return Math.Max(1, bits / 8);
    }

    public static ulong GetImageDataSize(Texture2D self)
    {
        var body = Body.Of(self);
        return (ulong)(body.Get("w", 4) * (long)body.Get("h", 4) * body.Get("bytes", 4));
    }

    public static IntPtr GetWritableImageData(Texture2D self, int frame)
    {
        var body = Body.Of(self);
        var memory = body.Get<IntPtr>(Body.MemoryKey);
        if (memory != IntPtr.Zero) return memory;
        long size = (long)GetImageDataSize(self);
        memory = Marshal.AllocHGlobal((IntPtr)size);
        unsafe
        {
            MemoryStub.MemSet((void*)memory, 0, size);
        }
        body.Set(Body.MemoryKey, memory);
        return memory;
    }

    public static bool Internal_CreateEmptyImpl(Texture2D mono)
    {
        Body.Attach(mono, new Body());
        return true;
    }

    private static Color32[] Pixels(Texture2D self)
    {
        var body = Body.Of(self);
        int count = body.Get("w", 4) * body.Get("h", 4);
        var pixels = body.Get<Color32[]>("pixels");
        if (pixels == null || pixels.Length != count) body.Set("pixels", pixels = new Color32[count]);
        return pixels;
    }

    public static bool get_isReadable(Texture2D self) => true;

    public static TextureFormat get_format(Texture2D self) => TextureFormat.RGBA32;

    public static Texture2D get_whiteTexture() => _white ??= new Texture2D(4, 4);

    public static Texture2D get_blackTexture() => get_whiteTexture();

    public static bool ReinitializeImpl(Texture2D self, int width, int height)
    {
        Body.Of(self).Set("w", width);
        Body.Of(self).Set("h", height);
        return true;
    }

    public static void SetPixelImpl(Texture2D self, int image, int mip, int x, int y, Color color)
    {
        int w = Body.Of(self).Get("w", 4), h = Body.Of(self).Get("h", 4);
        if (x >= 0 && y >= 0 && x < w && y < h) Pixels(self)[y * w + x] = color;
    }

    public static Color GetPixelImpl(Texture2D self, int image, int mip, int x, int y)
    {
        int w = Body.Of(self).Get("w", 4), h = Body.Of(self).Get("h", 4);
        return Pixels(self)[Mathf.Clamp(y, 0, h - 1) * w + Mathf.Clamp(x, 0, w - 1)];
    }

    public static Color[] GetPixels(Texture2D self, int x, int y, int blockWidth, int blockHeight, int miplevel)
    {
        var result = new Color[blockWidth * blockHeight];
        for (int j = 0; j < blockHeight; j++) for (int i = 0; i < blockWidth; i++) result[j * blockWidth + i] = GetPixelImpl(self, 0, 0, x + i, y + j);
        return result;
    }

    public static Color32[] GetPixels32(Texture2D self, int miplevel) => (Color32[])Pixels(self).Clone();

    public static void SetPixelsImpl(Texture2D self, int x, int y, int w, int h, Color[] pixel, int miplevel, int frame)
    {
        for (int j = 0; j < h; j++) for (int i = 0; i < w; i++) SetPixelImpl(self, 0, 0, x + i, y + j, pixel[j * w + i]);
    }

    public static void SetAllPixels32(Texture2D self, Color32[] colors, int miplevel)
    {
        if (miplevel == 0) Array.Copy(colors, Pixels(self), Math.Min(colors.Length, Pixels(self).Length));
    }

    public static bool LoadRawTextureDataImplArray(Texture2D self, byte[] data) => true;
}

[StandsFor("UnityEngine.RenderTexture")]
public static class RenderTextureStub
{
    public static void Internal_Create(RenderTexture rt) => Body.Attach(rt, new Body());

    public static int get_width(RenderTexture self) => Body.Of(self).Get("w", 4);

    public static void set_width(RenderTexture self, int value) => Body.Of(self).Set("w", value);

    public static int get_height(RenderTexture self) => Body.Of(self).Get("h", 4);

    public static void set_height(RenderTexture self, int value) => Body.Of(self).Set("h", value);

    public static bool Create(RenderTexture self) => true;

    public static bool IsCreated(RenderTexture self) => true;

    public static void SetRenderTextureDescriptor(RenderTexture self, RenderTextureDescriptor desc)
    {
        set_width(self, desc.width);
        set_height(self, desc.height);
    }

    public static RenderTexture GetTemporary_Internal(RenderTextureDescriptor desc) => new(desc);
}

[StandsFor("UnityEngine.Experimental.Rendering.GraphicsFormatUtility")]
public static class FormatStub
{
    public static uint ComputeMipChainSize_Native_2D(int width, int height, UnityEngine.Experimental.Rendering.GraphicsFormat format, int mipCount)
    {
        long bytes = Texture2DStub.Bytes(format.ToString()), sum = 0;
        for (int i = 0; mipCount < 0 ? width > 0 || height > 0 : i < mipCount; i++, width >>= 1, height >>= 1) sum += Math.Max(1, width) * (long)Math.Max(1, height) * bytes;
        return (uint)sum;
    }

    public static bool IsDepthStencilFormat(GraphicsFormat format) => format is >= GraphicsFormat.D16_UNorm and <= GraphicsFormat.D32_SFloat_S8_UInt;
}

[StandsFor("UnityEngine.Canvas")]
public static class CanvasStub
{
    private static Camera _spare;

    // у заготовки интерфейса камера проставлена руками
    public static Camera get_worldCamera(Canvas self) => Body.Of(self).Get<Camera>("camera") ?? Spare();

    public static void set_worldCamera(Canvas self, Camera value) => Body.Of(self).Set("camera", value);

    private static Camera Spare()
    {
        if (Body.Alive(_spare)) return _spare;
        var o = new GameObject("UI Camera");
        Object.DontDestroyOnLoad(o);
        return _spare = o.AddComponent<Camera>();
    }

    public static float get_scaleFactor(Canvas self) => 1f;

    public static Canvas get_rootCanvas(Canvas self)
    {
        var root = self;
        for (var place = Node.Of(self).Place; place != null; place = place.Parent) if (World.Find(place.Node, typeof(Canvas)) is Canvas found) root = found;
        return root;
    }

    public static bool get_isRootCanvas(Canvas self) => get_rootCanvas(self) == self;
}

[StandsFor("UnityEngine.CanvasGroup")]
public static class CanvasGroupStub
{
    public static float get_alpha(CanvasGroup self) => Body.Of(self).Get("alpha", 1f);

    public static void set_alpha(CanvasGroup self, float value) => Body.Of(self).Set("alpha", value);

    public static bool get_interactable(CanvasGroup self) => Body.Of(self).Get("interactable", true);

    public static void set_interactable(CanvasGroup self, bool value) => Body.Of(self).Set("interactable", value);
}

[StandsFor("UnityEngine.Sprite")]
public static class SpriteStub
{
    public static Sprite CreateSprite(Texture2D texture, Rect rect, Vector2 pivot, float pixelsPerUnit, uint extrude, SpriteMeshType meshType, Vector4 border, bool generateFallbackPhysicsShape, SecondarySpriteTexture[] secondaryTexture)
    {
        var sprite = (Sprite)FormatterServices.GetUninitializedObject(typeof(Sprite));
        var body = Body.Attach(sprite, new Body());
        body.Set("texture", texture);
        body.Set("rect", rect);
        return sprite;
    }

    public static Texture2D get_texture(Sprite self) => Body.Of(self).Get<Texture2D>("texture");

    public static Rect get_rect(Sprite self) => Body.Of(self).Get("rect", new Rect(0, 0, 4, 4));

    public static float get_pixelsPerUnit(Sprite self) => 100f;
}

[StandsFor("UnityEngine.ResourcesAPIInternal")]
public static class ResourcesStub
{
    public static Object Load(string path, Type systemTypeInstance) => Wilds.Load(path, systemTypeInstance);

    public static Shader FindShaderByName(string name) => Assets.Shader(name);

    public static Object[] LoadAll(string path, Type systemTypeInstance) => Array.Empty<Object>();
}

[StandsFor("UnityEngine.Resources")]
public static class UnloadStub
{
    public static AsyncOperation UnloadUnusedAssets() => Operations.Create(true);

    public static Object GetBuiltinResource(Type type, string path) => Wilds.Load(path, type);
}

[StandsFor("UnityEngine.DebugLogHandler")]
public static class LogStub
{
    public static void Internal_Log(LogType level, LogOption options, string msg, Object obj)
    {
        Output.Write(level.ToString(), msg);
        Tell(msg, "", level);
    }

    public static void Internal_LogException(Exception ex, Object obj)
    {
        Output.Write("Exception", ex.ToString());
        Tell($"{ex.GetType().Name}: {ex.Message}", ex.StackTrace, LogType.Exception);
    }

    // сбой у того, кто слушает журнал, не должен ронять игру
    private static void Tell(string text, string stack, LogType type)
    {
        try
        {
            Application.CallLogCallback(text, stack, type, true);
        }
        catch (Exception error)
        {
            Output.Write("Exception", "listener of the log: " + error);
        }
    }
}

[StandsFor("UnityEngine.Application")]
public static class ApplicationStub
{
    public static bool get_isPlaying() => true;
    public static bool get_isFocused() => true;
    public static bool get_isBatchMode() => true;
    public static string get_dataPath() => Game.DataPath;
    public static string get_persistentDataPath() => Game.PersistentPath;
    public static string get_temporaryCachePath() => Game.PersistentPath;
    public static string get_streamingAssetsPath() => Game.DataPath + "/StreamingAssets";
    public static string get_consoleLogPath() => Game.LogFile;
    public static string get_version() => Game.Version;
    public static string get_unityVersion() => "6000.0.0f1";
    public static string get_productName() => "VoxelTycoon";
    public static string get_companyName() => "VoxelTycoon";
    public static RuntimePlatform get_platform() => RuntimePlatform.WindowsPlayer;
    public static SystemLanguage get_systemLanguage() => SystemLanguage.English;

    // без Steam игра просит закрыться ещё в меню: нам он не нужен
    public static void Quit(int exitCode)
    {
        Game.QuitRequested = true;
    }
}

[StandsFor("UnityEngine.Screen")]
public static class ScreenStub
{
    public static int get_width() => 1280;
    public static int get_height() => 720;
    public static float get_dpi() => 96f;
    public static Resolution get_currentResolution() => new() { width = 1280, height = 720 };
    public static Resolution[] get_resolutions() => new[] { get_currentResolution() };
}

[StandsFor("UnityEngine.SystemInfo")]
public static class SystemInfoStub
{
    public static int GetMaxTextureSize() => 16384;
    public static OperatingSystemFamily GetOperatingSystemFamily() => OperatingSystemFamily.Windows;
    public static string GetDeviceUniqueIdentifier() => "simulator";
    public static GraphicsDeviceType GetGraphicsDeviceType() => GraphicsDeviceType.Null;
    public static bool SupportsTextureFormatNative(TextureFormat format) => true;
    public static bool HasRenderTextureNative(RenderTextureFormat format) => true;
    public static bool IsFormatSupported(GraphicsFormat format, GraphicsFormatUsage usage) => true;
    public static GraphicsFormat GetCompatibleFormat(GraphicsFormat format, GraphicsFormatUsage usage) => format;
}

[StandsFor("UnityEngine.Camera")]
public static class CameraStub
{
    private static Camera _main;

    // главная камера меняется раз за сцену, а спрашивают её на каждую пылинку: прежний ответ годится, пока она на месте
    public static Camera get_main()
    {
        if (Body.Alive(_main) && Node.Of(_main) is { Tag: "MainCamera", ActiveInHierarchy: true }) return _main;
        return _main = Search();
    }

    private static Camera Search() => World.Everything().Where(n => n.Tag == "MainCamera" && n.ActiveInHierarchy).Select(n => World.Find(n, typeof(Camera))).FirstOrDefault(c => c is not null) as Camera;

    public static float[] get_layerCullDistances(Camera self) => new float[32];

    // экран прогонов 1280 на 720; точка экрана — в пикселях от нижнего левого угла
    private static Vector3 View(Camera self, Vector3 position)
    {
        var place = Node.Of(self).Place;
        var local = Quaternion.Inverse(place.WorldRotation) * (position - place.WorldPosition);
        float half = Half(self, local.z);
        return new Vector3(half == 0f ? 0.5f : local.x / (half * get_aspect(self)) / 2f + 0.5f, half == 0f ? 0.5f : local.y / half / 2f + 0.5f, local.z);
    }

    private static Vector3 Point(Camera self, Vector3 view)
    {
        var place = Node.Of(self).Place;
        float half = Half(self, view.z);
        return place.WorldPosition + place.WorldRotation * new Vector3((view.x - 0.5f) * 2f * half * get_aspect(self), (view.y - 0.5f) * 2f * half, view.z);
    }

    private static float Half(Camera self, float distance) =>
        self.orthographic ? get_orthographicSize(self) : distance * Mathf.Tan(get_fieldOfView(self) * 0.5f * Mathf.Deg2Rad);

    private static Vector3 Share(Camera self, Vector3 screen) => new(screen.x / get_pixelWidth(self), screen.y / get_pixelHeight(self), screen.z);

    public static Vector3 WorldToViewportPoint(Camera self, Vector3 position, Camera.MonoOrStereoscopicEye eye) => View(self, position);

    public static Vector3 WorldToScreenPoint(Camera self, Vector3 position, Camera.MonoOrStereoscopicEye eye)
    {
        var view = View(self, position);
        return new Vector3(view.x * get_pixelWidth(self), view.y * get_pixelHeight(self), view.z);
    }

    public static Vector3 ViewportToWorldPoint(Camera self, Vector3 position, Camera.MonoOrStereoscopicEye eye) => Point(self, position);

    public static Vector3 ScreenToWorldPoint(Camera self, Vector3 position, Camera.MonoOrStereoscopicEye eye) => Point(self, Share(self, position));

    public static Vector3 ScreenToViewportPoint(Camera self, Vector3 position) => Share(self, position);

    public static Vector3 ViewportToScreenPoint(Camera self, Vector3 position) => new(position.x * get_pixelWidth(self), position.y * get_pixelHeight(self), position.z);

    public static Ray ViewportPointToRay(Camera self, Vector2 pos, Camera.MonoOrStereoscopicEye eye)
    {
        var from = Point(self, new Vector3(pos.x, pos.y, get_nearClipPlane(self)));
        return new Ray(from, Point(self, new Vector3(pos.x, pos.y, get_nearClipPlane(self) + 1f)) - from);
    }

    public static Ray ScreenPointToRay(Camera self, Vector2 pos, Camera.MonoOrStereoscopicEye eye) => ViewportPointToRay(self, Share(self, pos), eye);

    public static float get_aspect(Camera self) => 1280f / 720f;
    public static int get_pixelWidth(Camera self) => 1280;
    public static int get_pixelHeight(Camera self) => 720;
    public static float get_fieldOfView(Camera self) => Body.Of(self).Get("fov", 60f);
    public static void set_fieldOfView(Camera self, float value) => Body.Of(self).Set("fov", value);
    public static float get_nearClipPlane(Camera self) => Body.Of(self).Get("near", 0.3f);
    public static void set_nearClipPlane(Camera self, float value) => Body.Of(self).Set("near", value);
    public static float get_farClipPlane(Camera self) => Body.Of(self).Get("far", 1000f);
    public static void set_farClipPlane(Camera self, float value) => Body.Of(self).Set("far", value);
    public static float get_orthographicSize(Camera self) => Body.Of(self).Get("size", 5f);
    public static void set_orthographicSize(Camera self, float value) => Body.Of(self).Set("size", value);
}

[StandsFor("Unity.Collections.LowLevel.Unsafe.UnsafeUtility")]
public static unsafe class MemoryStub
{
    public static void* Malloc(long size, int alignment, Unity.Collections.Allocator allocator) => (void*)Marshal.AllocHGlobal((IntPtr)Math.Max(size, 1));

    public static void* MallocTracked(long size, int alignment, Unity.Collections.Allocator allocator, int callstacksToSkip) => Malloc(size, alignment, allocator);

    public static void Free(void* memory, Unity.Collections.Allocator allocator) => Marshal.FreeHGlobal((IntPtr)memory);

    public static void FreeTracked(void* memory, Unity.Collections.Allocator allocator) => Marshal.FreeHGlobal((IntPtr)memory);

    public static void MemCpy(void* destination, void* source, long size) => Buffer.MemoryCopy(source, destination, size, size);

    public static void MemMove(void* destination, void* source, long size) => Buffer.MemoryCopy(source, destination, size, size);

    public static void MemSet(void* destination, byte value, long size)
    {
        for (long i = 0; i < size; i++) ((byte*)destination)[i] = value;
    }

    public static int SizeOf(Type type) => Marshal.SizeOf(type);

    public static bool IsBlittable(Type type) => type.IsValueType;
}

[StandsFor("UnityEngine.Rendering.GlobalKeyword")]
public static class GlobalKeywordStub
{
    private static readonly List<string> Names = new();

    public static uint GetGlobalKeywordCount() => (uint)Names.Count + 1;

    public static uint GetGlobalKeywordIndex(string keyword)
    {
        CreateGlobalKeyword(keyword);
        return (uint)Names.IndexOf(keyword);
    }

    public static void CreateGlobalKeyword(string keyword)
    {
        if (!Names.Contains(keyword)) Names.Add(keyword);
    }
}

[StandsFor("UnityEngine.Input")]
public static class InputStub
{
    public static string get_compositionString() => "";
}
