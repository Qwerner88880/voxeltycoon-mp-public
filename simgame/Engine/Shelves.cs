using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SimGame.Engine;

// Файлы Unity из папки игры (resources.assets и другие): заготовки окон, формы путей, настройки.
// Описаний полей внутри них нет, поэтому скрипты читаются по правилам сериализации Unity — по самим классам игры.
// Проверка себя: у каждого скрипта должно прочитаться ровно столько байтов, сколько записано
public static class Shelves
{
    private static readonly Dictionary<string, Shelf> Open = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, List<(Shelf Shelf, long Id)>> _paths;
    private static readonly Queue<Action> Later = new();
    private static int _busy;

    public static readonly List<string> Misread = new();

    public static Object Load(string path, Type type)
    {
        if (_paths == null) ReadPaths();
        if (!_paths.TryGetValue(path, out var list)) return null;
        foreach (var (shelf, id) in list)
        {
            var found = Get(shelf, id);
            if (found is GameObject o && type != typeof(GameObject) && type != typeof(Object)) found = World.Find(Node.Of(o), type);
            if (type.IsInstanceOfType(found)) return found;
        }
        return null;
    }

    // Сцена как она лежит в игре
    public static void Scene(string file)
    {
        var shelf = Find(file);
        var roots = new List<Node>();
        foreach (var pair in shelf.Items)
        {
            if (pair.Value.Kind != 1) continue;
            var node = Node.Of((GameObject)Get(shelf, pair.Key));
            if (node.Place.Parent == null) roots.Add(node);
        }
        foreach (var root in roots) root.Template = false;
        foreach (var root in roots) World.WakeTree(root);
        shelf.Made.Clear();
    }

    public static Shelf Named(string name) => Find(name);

    private static Shelf Find(string name)
    {
        if (Open.TryGetValue(name, out var shelf)) return shelf;
        string file = Game.DataPath + "/" + name;
        return Open[name] = File.Exists(file) ? new Shelf(name, file) : null;
    }

    private static void ReadPaths()
    {
        _paths = new Dictionary<string, List<(Shelf, long)>>(StringComparer.OrdinalIgnoreCase);
        var shelf = Find("globalgamemanagers");
        var from = shelf.Read(shelf.Items.First(i => i.Value.Kind == 147).Key);
        for (int i = from.Int(); i > 0; i--)
        {
            string path = from.Text();
            var (home, id) = from.Link();
            if (home == null) continue;
            if (!_paths.TryGetValue(path, out var list)) _paths[path] = list = new List<(Shelf, long)>();
            list.Add((home, id));
        }
    }

    public static Shelf Neighbour(Shelf shelf, int file)
    {
        if (file == 0) return shelf;
        string name = shelf.Links[file - 1];
        return Find(name.Substring(name.LastIndexOf('/') + 1));
    }

    public static Object Get(Shelf shelf, long id)
    {
        if (shelf == null || id == 0 || !shelf.Items.TryGetValue(id, out var item)) return null;
        if (shelf.Made.TryGetValue(id, out var made) && Body.Alive(made)) return made;
        _busy++;
        try
        {
            made = Make(shelf, id, item);
        }
        finally
        {
            _busy--;
        }
        // поля заполняются, когда созданы все объекты, на которые они ссылаются
        if (_busy == 0) while (Later.Count > 0) Later.Dequeue()();
        return made;
    }

    private static Object Make(Shelf shelf, long id, Item item)
    {
        if (item.Kind is 4 or 224)
        {
            Tree(shelf, Root(shelf, id));
            return shelf.Made[id];
        }
        var from = shelf.Read(id);
        if (item.Kind == 1)
        {
            from.Int();
            var (_, place) = from.Link();
            Tree(shelf, Root(shelf, place));
            return shelf.Made[id];
        }
        if (item.Kind == 114 || Kinds.Component(item.Kind))
        {
            var (_, owner) = from.Link();
            if (owner != 0)
            {
                Get(shelf, owner);
                return shelf.Made.TryGetValue(id, out var part) ? part : null;
            }
        }
        if (item.Kind == 114)
        {
            from.Byte();
            from.Align();
            var type = Script(from.Link());
            string name = from.Text();
            if (type == null) return null;
            var made = (ScriptableObject)Activator.CreateInstance(type, true);
            Body.Of(made).Name = name;
            shelf.Made[id] = made;
            Later.Enqueue(() =>
            {
                Fill(made, from, name);
                var messages = Messages.For(type);
                messages.Awake?.Invoke(made);
                messages.OnEnable?.Invoke(made);
            });
            return made;
        }
        return shelf.Made[id] = Plain(item.Kind, from);
    }

    // Картинки, сетки, материалы: рисовать их некому, но имя и размеры игра спрашивает
    private static Object Plain(int kind, Input from)
    {
        var type = Kinds.Of(kind);
        if (type == null) return null;
        string name = kind == 48 ? "" : from.Text();
        switch (kind)
        {
            case 21:
                return new Material(Assets.Shader("any")) { name = name };
            case 28:
                from.Int();
                from.Byte();
                from.Byte();
                from.Align();
                return new Texture2D(from.Int(), from.Int()) { name = name };
            case 43:
                return new Mesh { name = name };
            case 48:
                return Assets.Shader("any");
            case 213:
                from.Skip(8);
                float width = from.Float(), height = from.Float();
                var sprite = Sprite.Create(new Texture2D((int)width + 1, (int)height + 1), new Rect(0f, 0f, width, height), Vector2.zero);
                sprite.name = name;
                return sprite;
        }
        var bare = (Object)FormatterServices.GetUninitializedObject(type);
        var body = Body.Attach(bare, new Body { Name = name });
        if (kind == 49) body.Set("text", from.Text());
        if (kind == 83)
        {
            from.Int();
            body.Set("channels", from.Int());
            body.Set("frequency", from.Int());
            from.Int();
            body.Set("length", from.Float());
        }
        return bare;
    }

    private static long Root(Shelf shelf, long place)
    {
        while (true)
        {
            var from = shelf.Read(place);
            from.Skip(12 + 40);
            from.Skip(from.Int() * 12);
            long father = from.Link().Id;
            if (father == 0) return place;
            place = father;
        }
    }

    private static void Tree(Shelf shelf, long root)
    {
        var node = Branch(shelf, root, null);
        node.Template = true;
        lock (World.Roots) World.Roots.Add(node);
    }

    private static Node Branch(Shelf shelf, long id, Place parent)
    {
        var from = shelf.Read(id);
        long owner = from.Link().Id;
        var body = shelf.Read(owner);
        var parts = new List<long>();
        for (int i = body.Int(); i > 0; i--) parts.Add(body.Link().Id);
        int layer = body.Int();
        string name = body.Text();
        int tag = body.Short();
        bool active = body.Byte() != 0;

        var o = (GameObject)FormatterServices.GetUninitializedObject(typeof(GameObject));
        var node = Body.Attach(o, new Node { Name = name, Layer = layer, Active = active, Tag = Tags(tag) });
        var transform = (Transform)FormatterServices.GetUninitializedObject(shelf.Items[id].Kind == 224 ? typeof(RectTransform) : typeof(Transform));
        var place = node.Place = Body.Attach(transform, new Place { Node = node, Name = name, Parent = parent });
        parent?.Children.Add(place);
        node.Parts.Add(place);
        shelf.Made[owner] = o;
        shelf.Made[id] = transform;
        place.Rotation = new Quaternion(from.Float(), from.Float(), from.Float(), from.Float());
        place.Position = new Vector3(from.Float(), from.Float(), from.Float());
        place.Scale = new Vector3(from.Float(), from.Float(), from.Float());
        var children = new List<long>();
        for (int i = from.Int(); i > 0; i--) children.Add(from.Link().Id);
        from.Link();
        if (transform is RectTransform)
        {
            foreach (string key in new[] { "min", "max", "anchored", "size", "pivot" }) place.Set(key, new Vector2(from.Float(), from.Float()));
        }
        foreach (long part in parts) if (part != id) Component(shelf, part, node);
        foreach (long child in children) Branch(shelf, child, place);
        return node;
    }

    private static void Component(Shelf shelf, long id, Node node)
    {
        var item = shelf.Items[id];
        var from = shelf.Read(id);
        from.Link();
        var type = Kinds.Of(item.Kind);
        if (item.Kind == 114)
        {
            bool enabled = from.Byte() != 0;
            from.Align();
            type = Script(from.Link());
            string name = from.Text();
            if (type == null) return;
            var made = World.Make(node, type);
            made.Enabled = enabled;
            shelf.Made[id] = made.Owner;
            Later.Enqueue(() => Fill(made.Owner, from, type.FullName));
            return;
        }
        if (type == null)
        {
            Note($"component {item.Kind} of {node.Name} is unknown");
            return;
        }
        var part = World.Make(node, type);
        shelf.Made[id] = part.Owner;
        if (Kinds.Switched(type)) part.Enabled = from.Byte() != 0;
        from.Align();
        switch (item.Kind)
        {
            case 33:
                var (home, mesh) = from.Link();
                Later.Enqueue(() => part.Set("mesh", Get(home, mesh)));
                break;
            case 225:
                part.Set("alpha", from.Float());
                break;
        }
    }

    private static Type Script((Shelf Shelf, long Id) link)
    {
        if (link.Shelf == null || link.Id == 0) return null;
        if (link.Shelf.Scripts.TryGetValue(link.Id, out var type)) return type;
        var from = link.Shelf.Read(link.Id);
        from.Text();
        from.Skip(4 + 16);
        string name = from.Text(), space = from.Text(), home = from.Text();
        if (home.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) home = home.Substring(0, home.Length - 4);
        try
        {
            type = Assembly.Load(home).GetType(space.Length == 0 ? name : space + "." + name);
        }
        catch (Exception)
        {
            type = null;
        }
        if (type == null) Note($"script {space}.{name} of {home} is not in the game");
        return link.Shelf.Scripts[link.Id] = type;
    }

    private static void Fill(Object target, Input from, string what)
    {
        try
        {
            foreach (var field in Cloner.Of(target.GetType())) field.SetValue(target, from.Value(field.FieldType, 0));
            from.Align();
            if (from.Left != 0) Note($"{what}: {from.Left} bytes are left");
        }
        catch (Exception error)
        {
            Note($"{what}: {error.GetType().Name} {error.Message}");
        }
        if (target is ISerializationCallbackReceiver receiver) receiver.OnAfterDeserialize();
    }

    private static void Note(string text)
    {
        if (Misread.Contains(text)) return;
        Misread.Add(text);
        Output.Write("Error", "unity file: " + text);
    }

    // встроенные метки Unity; своих у игры нет
    private static string Tags(int tag) => tag switch { 1 => "Respawn", 2 => "Finish", 3 => "EditorOnly", 5 => "MainCamera", 6 => "Player", 7 => "GameController", _ => "Untagged" };
}

public struct Item
{
    public int Kind;
    public long Start;
    public int Size;
}

// Файл читается прямо из общей памяти Windows: он один на все стороны всех партий, а не по копии у каждой
public sealed unsafe class Shelf
{
    public readonly string Name;
    public readonly Dictionary<long, Item> Items = new();
    public readonly Dictionary<long, Object> Made = new();
    public readonly Dictionary<long, Type> Scripts = new();
    public readonly List<string> Links = new();
    private readonly byte* _bytes;
    private readonly System.IO.MemoryMappedFiles.MemoryMappedViewAccessor _view;

    public Shelf(string name, string file)
    {
        Name = name;
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            _view = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(stream, null, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read, HandleInheritability.None, true)
                .CreateViewAccessor(0, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read);
        }
        byte* bytes = null;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref bytes);
        _bytes = bytes;
        int version = (bytes[8] << 24) | (bytes[9] << 16) | (bytes[10] << 8) | bytes[11];
        if (version != 22 || bytes[16] != 0) throw new InvalidDataException($"{name}: format {version} is unknown");
        long start = 0;
        for (int i = 32; i < 40; i++) start = (start << 8) | bytes[i];
        var from = new Input(this, bytes, 48, (int)new FileInfo(file).Length - 48);
        from.Line();
        from.Int();
        if (from.Byte() != 0) throw new InvalidDataException(name + ": descriptions of fields are not expected");
        var kinds = new int[from.Int()];
        for (int i = 0; i < kinds.Length; i++)
        {
            kinds[i] = from.Int();
            from.Skip(3 + 16 + (kinds[i] == 114 ? 16 : 0));
        }
        for (int i = from.Int(); i > 0; i--)
        {
            from.Align(0);
            long id = from.Long();
            Items[id] = new Item { Start = start + from.Long(), Size = from.Int(), Kind = kinds[from.Int()] };
        }
        for (int i = from.Int(); i > 0; i--)
        {
            from.Int();
            from.Align(0);
            from.Long();
        }
        for (int i = from.Int(); i > 0; i--)
        {
            from.Line();
            from.Skip(20);
            Links.Add(from.Line());
        }
    }

    public Input Read(long id)
    {
        var item = Items[id];
        return new Input(this, _bytes, (int)item.Start, item.Size);
    }
}

public sealed unsafe class Input
{
    private readonly Shelf _shelf;
    private readonly byte* _bytes;
    private readonly int _start;
    private readonly int _end;
    private int _at;

    public Input(Shelf shelf, byte* bytes, int start, int size)
    {
        _shelf = shelf;
        _bytes = bytes;
        _start = _at = start;
        _end = start + size;
    }

    public int Left => _end - _at;

    private int Take(int size)
    {
        int at = _at;
        if (size < 0 || at + size > _end) throw new EndOfStreamException();
        _at += size;
        return at;
    }

    public void Skip(int size) => Take(size);

    public void Align() => Align(_start);

    public void Align(int from) => _at = Math.Min(_end, from + ((_at - from + 3) & ~3));

    public byte Byte() => _bytes[Take(1)];

    public int Short() => *(ushort*)(_bytes + Take(2));

    public int Int() => *(int*)(_bytes + Take(4));

    public long Long() => *(long*)(_bytes + Take(8));

    public float Float() => *(float*)(_bytes + Take(4));

    public string Line()
    {
        int at = _at;
        while (_bytes[_at] != 0) _at++;
        return Encoding.UTF8.GetString(_bytes + at, _at++ - at);
    }

    public string Text()
    {
        int size = Int();
        string text = Encoding.UTF8.GetString(_bytes + Take(size), size);
        Align();
        return text;
    }

    public (Shelf Shelf, long Id) Link()
    {
        int file = Int();
        long id = Long();
        return (id == 0 ? null : Shelves.Neighbour(_shelf, file), id);
    }

    public object Value(Type type, int depth, bool packed = false)
    {
        if (type.IsEnum) return Enum.ToObject(type, Value(Enum.GetUnderlyingType(type), depth, packed));
        if (type.IsPrimitive)
        {
            object value = Type.GetTypeCode(type) switch
            {
                TypeCode.Boolean => Byte() != 0,
                TypeCode.Byte => Byte(),
                TypeCode.SByte => (sbyte)Byte(),
                TypeCode.Char => (char)Short(),
                TypeCode.Int16 => (short)Short(),
                TypeCode.UInt16 => (ushort)Short(),
                TypeCode.Int32 => Int(),
                TypeCode.UInt32 => (uint)Int(),
                TypeCode.Int64 => Long(),
                TypeCode.UInt64 => (ulong)Long(),
                TypeCode.Single => Float(),
                TypeCode.Double => *(double*)(_bytes + Take(8)),
                _ => throw new NotSupportedException(type.Name),
            };
            if (!packed) Align();
            return value;
        }
        if (type == typeof(string)) return Text();
        if (typeof(Object).IsAssignableFrom(type))
        {
            var (shelf, id) = Link();
            var found = Shelves.Get(shelf, id);
            return type.IsInstanceOfType(found) ? found : null;
        }
        if (type.IsArray || type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
        {
            var of = type.IsArray ? type.GetElementType()! : type.GetGenericArguments()[0];
            int count = Int();
            if (count < 0 || count > Left) throw new EndOfStreamException($"{count} elements of {of.Name}");
            var array = Array.CreateInstance(of, count);
            for (int i = 0; i < count; i++) array.SetValue(Value(of, depth, true), i);
            Align();
            return type.IsArray ? array : Activator.CreateInstance(type, array);
        }
        if (type == typeof(AnimationCurve))
        {
            var keys = new Keyframe[Int()];
            for (int i = 0; i < keys.Length; i++)
            {
                var key = new Keyframe(Float(), Float(), Float(), Float()) { weightedMode = (WeightedMode)Int() };
                key.inWeight = Float();
                key.outWeight = Float();
                keys[i] = key;
            }
            var curve = new AnimationCurve(keys) { preWrapMode = Wrap(Int()), postWrapMode = Wrap(Int()) };
            Int();
            return curve;
        }
        if (type == typeof(Gradient))
        {
            var colors = new Color[8];
            for (int i = 0; i < 8; i++) colors[i] = new Color(Float(), Float(), Float(), Float());
            float[] at = new float[16];
            for (int i = 0; i < 16; i++) at[i] = Short() / 65535f;
            var mode = (GradientMode)Byte();
            Byte();
            int first = Byte(), second = Byte();
            return new Gradient
            {
                colorKeys = Enumerable.Range(0, first).Select(i => new GradientColorKey(colors[i], at[i])).ToArray(),
                alphaKeys = Enumerable.Range(0, second).Select(i => new GradientAlphaKey(colors[i].a, at[8 + i])).ToArray(),
                mode = mode,
            };
        }
        if (type == typeof(RectOffset)) return new RectOffset(Int(), Int(), Int(), Int());
        if (type == typeof(Color32)) return new Color32(Byte(), Byte(), Byte(), Byte());
        object made = type.IsValueType ? Activator.CreateInstance(type) : Born(type);
        foreach (var field in Fields(type)) field.SetValue(made, Value(field.FieldType, depth + 1));
        if (made is ISerializationCallbackReceiver receiver) receiver.OnAfterDeserialize();
        return made;
    }

    private static WrapMode Wrap(int saved) => saved switch { 0 => WrapMode.PingPong, 1 => WrapMode.Loop, _ => WrapMode.ClampForever };

    private static object Born(Type type) =>
        type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null)?.Invoke(null) ?? FormatterServices.GetUninitializedObject(type);

    private static IEnumerable<FieldInfo> Fields(Type type)
    {
        // Vector3, Rect и подобные лежат целиком, вместе со скрытыми полями
        if (type.IsValueType && type.Namespace == "UnityEngine") return type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return Cloner.Of(type);
    }
}

// Номера встроенных классов Unity
internal static class Kinds
{
    private static readonly Dictionary<int, string> Names = new()
    {
        [20] = "Camera", [21] = "Material", [23] = "MeshRenderer", [28] = "Texture2D", [33] = "MeshFilter", [43] = "Mesh", [48] = "Shader", [49] = "TextAsset",
        [54] = "Rigidbody", [64] = "MeshCollider", [65] = "BoxCollider", [74] = "AnimationClip", [81] = "AudioListener", [82] = "AudioSource", [83] = "AudioClip",
        [84] = "RenderTexture", [89] = "Cubemap", [91] = "RuntimeAnimatorController", [95] = "Animator", [96] = "TrailRenderer", [102] = "TextMesh", [108] = "Light",
        [111] = "Animation", [117] = "Texture3D", [120] = "LineRenderer", [128] = "Font", [135] = "SphereCollider", [136] = "CapsuleCollider",
        [137] = "SkinnedMeshRenderer", [143] = "CharacterController", [187] = "Texture2DArray", [198] = "ParticleSystem", [199] = "ParticleSystemRenderer",
        [205] = "LODGroup", [212] = "SpriteRenderer", [213] = "Sprite", [215] = "ReflectionProbe", [222] = "CanvasRenderer", [223] = "Canvas", [225] = "CanvasGroup",
        [241] = "Audio.AudioMixer", [243] = "Audio.AudioMixerGroup", [245] = "Audio.AudioMixerSnapshot", [328] = "Video.VideoPlayer", [329] = "Video.VideoClip",
    };

    private static readonly Dictionary<int, Type> Types = new();

    public static Type Of(int kind)
    {
        if (Types.TryGetValue(kind, out var type)) return type;
        if (Names.TryGetValue(kind, out string name))
        {
            foreach (string module in new[] { "Core", "Audio", "Animation", "Physics", "TextRendering", "UI", "ParticleSystem", "Video" })
            {
                type = Assembly.Load($"UnityEngine.{module}Module").GetType("UnityEngine." + name);
                if (type != null) break;
            }
        }
        return Types[kind] = type;
    }

    public static bool Component(int kind) => Of(kind) is { } type && typeof(Component).IsAssignableFrom(type);

    public static bool Switched(Type type) =>
        typeof(Behaviour).IsAssignableFrom(type) || typeof(Renderer).IsAssignableFrom(type);
}
