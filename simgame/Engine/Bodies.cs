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
    public Dictionary<string, object> Values;

    public static readonly Dictionary<int, Object> ById = new();

    public static T Attach<T>(Object owner, T body) where T : Body
    {
        body.Owner = owner;
        body.Id = System.Threading.Interlocked.Increment(ref _last);
        owner.__sim = body;
        owner.m_CachedPtr = (IntPtr)body.Id;
        lock (ById) ById[body.Id] = owner;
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
        lock (ById) ById.Remove(body.Id);
    }

    public T Get<T>(string key, T otherwise = default) => Values != null && Values.TryGetValue(key, out object value) && value is T typed ? typed : otherwise;

    public void Set(string key, object value) => (Values ??= new Dictionary<string, object>())[key] = value;

    public virtual Body Copy()
    {
        var copy = (Body)MemberwiseClone();
        if (Values != null)
        {
            copy.Values = new Dictionary<string, object>(Values);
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
            _position = value;
            if (Solids != 0) Engine.Solids.Moved(this);
        }
    }

    public Quaternion Rotation
    {
        get => _rotation;
        set
        {
            _rotation = value;
            if (Solids != 0) Engine.Solids.Moved(this);
        }
    }

    public Vector3 Scale
    {
        get => _scale;
        set
        {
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
