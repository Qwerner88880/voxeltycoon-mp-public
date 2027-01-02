using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SimGame.Engine;

// То, что у Unity хранится на стороне движка: висит на поле __sim
public class Body
{
    public const string MemoryKey = "memory";

    private static int _last = 1000;

    public Object Owner;
    public string Name = "";
    public int Id;
    public HideFlags Flags;
    public Bag Values;

    // номера выдаются подряд: место в массиве втрое меньше строки словаря
    private static Object[] _byId = new Object[1 << 16];
    private static readonly object Gate = new();

    public static Object ById(int id)
    {
        var all = _byId;
        return id > 0 && id < all.Length ? all[id] : null;
    }

    public static void Know(int id, Object owner)
    {
        lock (Gate)
        {
            if (id >= _byId.Length) Array.Resize(ref _byId, Math.Max(id + 1, _byId.Length * 3 / 2));
            _byId[id] = owner;
        }
    }

    public static T Attach<T>(Object owner, T body) where T : Body
    {
        body.Owner = owner;
        body.Id = System.Threading.Interlocked.Increment(ref _last);
        owner.__sim = body;
        owner.m_CachedPtr = (IntPtr)body.Id;
        Know(body.Id, owner);
        return body;
    }

    public static void Ensure(Object owner)
    {
        if (!Alive(owner)) Attach(owner, new Body());
    }

    public static void Detach(Object owner)
    {
        if (owner.__sim is not Body body || owner.m_CachedPtr == IntPtr.Zero) return;
        owner.m_CachedPtr = IntPtr.Zero;
        var memory = body.Get<IntPtr>(MemoryKey);
        if (memory != IntPtr.Zero)
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(memory);
            body.Values.Remove(MemoryKey);
        }
        Know(body.Id, null);
    }

    // Со сменой сцены Unity выгружает картинки, модели и материалы, на которые больше никто не ссылается.
    // Список по номерам сам держит всех: на время уборки отпускаем, кто выжил — возвращаем
    public static void Unload()
    {
        var loose = new List<(int Id, System.Runtime.InteropServices.GCHandle Handle, IntPtr Memory)>();
        lock (Gate)
        {
            for (int i = 0; i < _byId.Length; i++)
            {
                if (_byId[i] is not { } one || one.__sim is not Body body || body is Node or Part || body.Flags != HideFlags.None) continue;
                loose.Add((i, System.Runtime.InteropServices.GCHandle.Alloc(one, System.Runtime.InteropServices.GCHandleType.Weak), body.Get<IntPtr>(MemoryKey)));
                _byId[i] = null;
            }
        }
        GC.Collect();
        foreach (var (id, handle, memory) in loose)
        {
            if (handle.Target is Object alive) Know(id, alive);
            else if (memory != IntPtr.Zero) System.Runtime.InteropServices.Marshal.FreeHGlobal(memory);
            handle.Free();
        }
    }

    public T Get<T>(string key, T otherwise = default) => Values != null && Values.TryGetValue(key, out object value) && value is T typed ? typed : otherwise;

    public void Set(string key, object value) => (Values ??= new Bag())[key] = value;

    public virtual Body Copy()
    {
        var copy = (Body)MemberwiseClone();
        if (Values != null)
        {
            copy.Values = new Bag(Values);
            copy.Values.Remove(MemoryKey);
        }
        return copy;
    }

    public static Body Of(Object o)
    {
        if (o is null || o.m_CachedPtr == IntPtr.Zero) throw new NullReferenceException(o is null ? "no object" : $"{o.GetType().Name} is destroyed");
        return (Body)o.__sim;
    }

    public static bool Alive(Object o) => o is not null && o.m_CachedPtr != IntPtr.Zero;
}

// Свойства объекта: их два-три, а объектов с ними под семьдесят тысяч. Словарь на каждого весил втрое больше самих свойств
public sealed class Bag : IEnumerable<KeyValuePair<string, object>>
{
    private KeyValuePair<string, object>[] _items;
    private int _count;

    public Bag() => _items = new KeyValuePair<string, object>[2];

    public Bag(Bag from)
    {
        _count = from._count;
        _items = new KeyValuePair<string, object>[Math.Max(1, _count)];
        Array.Copy(from._items, _items, _count);
    }

    private int Find(string key)
    {
        for (int i = 0; i < _count; i++)
        {
            string have = _items[i].Key;
            if (ReferenceEquals(have, key) || have.Length == key.Length && string.Equals(have, key)) return i;
        }
        return -1;
    }

    public bool TryGetValue(string key, out object value)
    {
        int at = Find(key);
        value = at < 0 ? null : _items[at].Value;
        return at >= 0;
    }

    public object this[string key]
    {
        set
        {
            int at = Find(key);
            if (at < 0)
            {
                if (_count == _items.Length) Array.Resize(ref _items, _count * 2);
                at = _count++;
            }
            _items[at] = new KeyValuePair<string, object>(key, value);
        }
    }

    public void Remove(string key)
    {
        int at = Find(key);
        if (at < 0) return;
        _count--;
        Array.Copy(_items, at + 1, _items, at, _count - at);
        _items[_count] = default;
    }

    // ссылки на размноженные объекты ведут к их копиям
    public void Swap(Dictionary<Object, Object> map)
    {
        for (int i = 0; i < _count; i++)
        {
            if (_items[i].Value is Object o && map.TryGetValue(o, out var other)) _items[i] = new KeyValuePair<string, object>(_items[i].Key, other);
        }
    }

    public IEnumerator<KeyValuePair<string, object>> GetEnumerator()
    {
        for (int i = 0; i < _count; i++) yield return _items[i];
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

public sealed class Node : Body
{
    public readonly List<Part> Parts = new();
    public Place Place;
    public bool Active = true;
    public int Layer;
    public string Tag = "Untagged";
    public bool Persistent;
    // заготовка: не живёт в мире, пока её не размножат
    public bool Template;
    // интерфейс игры лежит в закрытых файлах Unity; такая заготовка сама достраивает то, что у неё ищут
    public bool Wild;

    public GameObject Object => (GameObject)Owner;

    // идёт Awake этого объекта: если он сам себя выключил, для поиска частей он до конца Awake ещё включён
    public bool Waking;

    public bool ActiveInHierarchy => Chain(false);

    public bool Visible => Chain(true);

    private bool Chain(bool waking)
    {
        for (var place = Place; place != null; place = place.Parent)
        {
            if (!place.Node.Active && !(waking && place.Node.Waking) || place.Node.Template) return false;
        }
        return true;
    }

    public static Node Of(GameObject o) => (Node)Body.Of(o);

    public static Node Of(Component o) => ((Part)Body.Of(o)).Node;
}

public class Part : Body
{
    public Node Node;
    public bool Enabled = true;
    public bool Awoken;
    public bool Started;
    public bool Running;
    // стоит в списках кадра (Loop)
    public bool Listed;
    public Messages Messages;

    public Component Component => (Component)Owner;
}

public sealed class Place : Part
{
    public Place Parent;
    public readonly List<Place> Children = new();
    // сколько твёрдых частей у объекта и под ним
    public int Solids;
    private Vector3 _position;
    private Quaternion _rotation = Quaternion.identity;
    private Vector3 _scale = Vector3.one;

    public Vector3 Position
    {
        get => _position;
        set
        {
            // стоящим машинам игра каждый кадр пишет прежнее место
            if (_position.Equals(value)) return;
            _position = value;
            if (Solids != 0) Engine.Solids.Moved(this);
        }
    }

    public Quaternion Rotation
    {
        get => _rotation;
        set
        {
            if (_rotation.Equals(value)) return;
            _rotation = value;
            if (Solids != 0) Engine.Solids.Moved(this);
        }
    }

    public Vector3 Scale
    {
        get => _scale;
        set
        {
            if (_scale.Equals(value)) return;
            _scale = value;
            if (Solids != 0) Engine.Solids.Moved(this);
        }
    }

    public Transform Transform => (Transform)Owner;

    public static Place Of(Transform o) => (Place)Body.Of(o);

    public void World(out Vector3 position, out Quaternion rotation, out Vector3 scale)
    {
        position = Position;
        rotation = Rotation;
        scale = Scale;
        for (var up = Parent; up != null; up = up.Parent)
        {
            position = up.Position + up.Rotation * Vector3.Scale(up.Scale, position);
            rotation = up.Rotation * rotation;
            scale = Vector3.Scale(up.Scale, scale);
        }
    }

    public Vector3 ToWorld(Vector3 point)
    {
        for (var at = this; at != null; at = at.Parent) point = at.Position + at.Rotation * Vector3.Scale(at.Scale, point);
        return point;
    }

    public Vector3 ToLocal(Vector3 point)
    {
        if (Parent != null) point = Parent.ToLocal(point);
        return Divide(Quaternion.Inverse(Rotation) * (point - Position), Scale);
    }

    public Quaternion WorldRotation
    {
        get
        {
            var rotation = Rotation;
            for (var up = Parent; up != null; up = up.Parent) rotation = up.Rotation * rotation;
            return rotation;
        }
    }

    public Vector3 WorldPosition
    {
        get => Parent == null ? Position : Parent.ToWorld(Position);
        set => Position = Parent == null ? value : Parent.ToLocal(value);
    }

    public void SetWorldRotation(Quaternion value) => Rotation = Parent == null ? value : Quaternion.Inverse(Parent.WorldRotation) * value;

    public static Vector3 Divide(Vector3 a, Vector3 b) => new(b.x == 0f ? 0f : a.x / b.x, b.y == 0f ? 0f : a.y / b.y, b.z == 0f ? 0f : a.z / b.z);
}
