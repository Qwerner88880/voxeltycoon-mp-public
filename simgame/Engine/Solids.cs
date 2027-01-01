using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace SimGame.Engine;

// Физика в том объёме, в каком на неё опираются правила игры: касание машин, взрыв рядом с машиной, расстояние
// между постройками, луч вниз под ногами. Куда отлетают обломки, не считается: они остаются на месте аварии,
// да и в настоящей игре это каждый раз по-разному
public sealed class Solid
{
    public Part Part;
    public Place Place;
    // ящик в мире: середина, половины сторон, поворот
    public Vector3 Center, Half, Min, Max;
    public Quaternion Turn;
    public bool Dirty = true;
    public readonly List<(int, int)> Cells = new();
    public int Mark;

    public Collider Collider => (Collider)Part.Owner;
    public bool On => Part.Enabled && Part.Node.ActiveInHierarchy;
    public bool Trigger;
    // клетки сетки, в которых он записан
    public int X1, X2, Z1, Z2;
}

public static class Solids
{
    private const float Cell = 16f;
    private const int Many = 64;

    private static readonly Dictionary<Part, Solid> All = new();
    private static readonly Dictionary<(int, int), List<Solid>> Grid = new();
    private static readonly List<Solid> Large = new();
    private static readonly List<Solid> Changed = new();
    private static readonly HashSet<(Solid, Solid)> Ignored = new();
    private static Dictionary<(Solid, Solid), int> _touching = new();
    private static uint[] _layers;
    private static int _mark;

    public static bool Any => All.Count > 0;

    public static Solid Of(Collider collider) => All[(Part)Body.Of(collider)];

    public static void Add(Part part)
    {
        if (part.Owner is not Collider) return;
        var solid = All[part] = new Solid { Part = part, Place = part.Node.Place };
        Changed.Add(solid);
        Count(part.Node.Place, 1);
    }

    public static void Drop(Part part)
    {
        if (part.Owner is not Collider || !All.TryGetValue(part, out var solid)) return;
        All.Remove(part);
        Leave(solid);
        Count(part.Node.Place, -1);
        Ignored.RemoveWhere(p => p.Item1 == solid || p.Item2 == solid);
    }

    public static void Count(Place place, int change)
    {
        if (change != 0) for (; place != null; place = place.Parent) place.Solids += change;
    }

    public static void Moved(Place place)
    {
        if (place.Solids == 0) return;
        foreach (var part in place.Node.Parts) if (part.Owner is Collider) Spoil(part);
        foreach (var child in place.Children) Moved(child);
    }

    public static void Spoil(Part part)
    {
        if (!All.TryGetValue(part, out var solid) || solid.Dirty) return;
        solid.Dirty = true;
        Changed.Add(solid);
    }

    private static void Leave(Solid solid)
    {
        foreach (var cell in solid.Cells) Grid[cell].Remove(solid);
        solid.Cells.Clear();
        Large.Remove(solid);
    }

    private static void Settle()
    {
        if (Changed.Count == 0) return;
        foreach (var solid in Changed)
        {
            solid.Dirty = false;
            if (!All.ContainsKey(solid.Part)) continue;
            Measure(solid);
            int x1 = Floor(solid.Min.x), x2 = Floor(solid.Max.x), z1 = Floor(solid.Min.z), z2 = Floor(solid.Max.z);
            // машина почти всегда остаётся в тех же клетках
            if (solid.Cells.Count > 0 && solid.X1 == x1 && solid.X2 == x2 && solid.Z1 == z1 && solid.Z2 == z2) continue;
            Leave(solid);
            (solid.X1, solid.X2, solid.Z1, solid.Z2) = (x1, x2, z1, z2);
            if ((long)(x2 - x1 + 1) * (z2 - z1 + 1) > Many)
            {
                Large.Add(solid);
                continue;
            }
            for (int x = x1; x <= x2; x++)
            {
                for (int z = z1; z <= z2; z++)
                {
                    if (!Grid.TryGetValue((x, z), out var list)) Grid[(x, z)] = list = new List<Solid>();
                    list.Add(solid);
                    solid.Cells.Add((x, z));
                }
            }
        }
        Changed.Clear();
    }

    private static int Floor(float value) => (int)Math.Floor(Mathf.Clamp(value, -1e6f, 1e6f) / Cell);

    private static void Measure(Solid solid)
    {
        solid.Trigger = solid.Part.Get("trigger", false);
        Vector3 center, size;
        switch (solid.Collider)
        {
            case BoxCollider:
                center = solid.Part.Get("center", Vector3.zero);
                size = solid.Part.Get("size", Vector3.one);
                break;
            case MeshCollider:
                var mesh = solid.Part.Get<Mesh>("mesh");
                var bounds = Body.Alive(mesh) ? mesh.bounds : default;
                center = bounds.center;
                size = bounds.size;
                break;
            case CapsuleCollider:
                center = solid.Part.Get("center", Vector3.zero);
                float wide = solid.Part.Get("radius", 0.5f) * 2f;
                size = new Vector3(wide, Mathf.Max(wide, solid.Part.Get("height", 1f)), wide);
                break;
            default:
                center = solid.Part.Get("center", Vector3.zero);
                size = Vector3.one * (solid.Part.Get("radius", 0.5f) * 2f);
                break;
        }
        solid.Place.World(out _, out solid.Turn, out var scale);
        solid.Center = solid.Place.ToWorld(center);
        var half = Vector3.Scale(size, scale) * 0.5f;
        solid.Half = new Vector3(Mathf.Abs(half.x), Mathf.Abs(half.y), Mathf.Abs(half.z));
        var reach = Reach(solid.Half, solid.Turn);
        solid.Min = solid.Center - reach;
        solid.Max = solid.Center + reach;
    }

    private static Vector3 Reach(Vector3 half, Quaternion turn)
    {
        Vector3 x = turn * new Vector3(half.x, 0f, 0f), y = turn * new Vector3(0f, half.y, 0f), z = turn * new Vector3(0f, 0f, half.z);
        return new Vector3(Mathf.Abs(x.x) + Mathf.Abs(y.x) + Mathf.Abs(z.x), Mathf.Abs(x.y) + Mathf.Abs(y.y) + Mathf.Abs(z.y), Mathf.Abs(x.z) + Mathf.Abs(y.z) + Mathf.Abs(z.z));
    }

    public static Bounds BoundsOf(Collider collider)
    {
        var solid = Of(collider);
        if (solid.Dirty) Measure(solid);
        return new Bounds(solid.Center, solid.Max - solid.Min);
    }

    // Все, чей ящик задевает область
    private static IEnumerable<Solid> Near(Vector3 min, Vector3 max, int mask, QueryTriggerInteraction triggers)
    {
        Settle();
        int mark = ++_mark;
        int x1 = Floor(min.x), x2 = Floor(max.x), z1 = Floor(min.z), z2 = Floor(max.z);
        IEnumerable<Solid> candidates = Large;
        if ((long)(x2 - x1 + 1) * (z2 - z1 + 1) > 4096) candidates = All.Values;
        else
        {
            var found = new List<Solid>(Large);
            for (int x = x1; x <= x2; x++) for (int z = z1; z <= z2; z++) if (Grid.TryGetValue((x, z), out var list)) found.AddRange(list);
            candidates = found;
        }
        foreach (var solid in candidates)
        {
            if (solid.Mark == mark) continue;
            solid.Mark = mark;
            if ((mask & (1 << solid.Part.Node.Layer)) == 0 || triggers == QueryTriggerInteraction.Ignore && solid.Trigger) continue;
            if (solid.Min.x > max.x || solid.Max.x < min.x || solid.Min.y > max.y || solid.Max.y < min.y || solid.Min.z > max.z || solid.Max.z < min.z) continue;
            if (solid.On) yield return solid;
        }
    }

    public static int OverlapBox(Vector3 center, Vector3 half, Quaternion turn, Collider[] results, int mask, QueryTriggerInteraction triggers)
    {
        half = new Vector3(Mathf.Abs(half.x), Mathf.Abs(half.y), Mathf.Abs(half.z));
        var reach = Reach(half, turn);
        return Fill(Near(center - reach, center + reach, mask, triggers).Where(s => Cross(center, half, turn, s.Center, s.Half, s.Turn)), results);
    }

    public static int OverlapSphere(Vector3 center, float radius, Collider[] results, int mask, QueryTriggerInteraction triggers)
    {
        var reach = Vector3.one * radius;
        return Fill(Near(center - reach, center + reach, mask, triggers).Where(s => (Closest(s, center) - center).sqrMagnitude <= radius * radius), results);
    }

    public static int OverlapCapsule(Vector3 a, Vector3 b, float radius, Collider[] results, int mask, QueryTriggerInteraction triggers)
    {
        var reach = Vector3.one * radius;
        return Fill(Near(Vector3.Min(a, b) - reach, Vector3.Max(a, b) + reach, mask, triggers).Where(s => Distance(s, a, b) <= radius), results);
    }

    private static float Distance(Solid solid, Vector3 a, Vector3 b)
    {
        // расстояние вдоль отрезка выпукло: достаточно сужать его с двух сторон
        float from = 0f, to = 1f;
        float At(float t)
        {
            var point = Vector3.Lerp(a, b, t);
            return (Closest(solid, point) - point).magnitude;
        }
        for (int i = 0; i < 24; i++)
        {
            float left = from + (to - from) / 3f, right = to - (to - from) / 3f;
            if (At(left) < At(right)) to = right;
            else from = left;
        }
        return At((from + to) / 2f);
    }

    private static int Fill(IEnumerable<Solid> found, Collider[] results)
    {
        int count = 0;
        foreach (var solid in found)
        {
            if (count == results.Length) break;
            results[count++] = solid.Collider;
        }
        return count;
    }

    public static Vector3 Closest(Solid solid, Vector3 point)
    {
        if (solid.Dirty) Measure(solid);
        var local = Quaternion.Inverse(solid.Turn) * (point - solid.Center);
        local = new Vector3(Mathf.Clamp(local.x, -solid.Half.x, solid.Half.x), Mathf.Clamp(local.y, -solid.Half.y, solid.Half.y), Mathf.Clamp(local.z, -solid.Half.z, solid.Half.z));
        return solid.Center + solid.Turn * local;
    }

    // Пересекаются ли два повёрнутых ящика: ищем ось, вдоль которой между ними есть просвет
    private static bool Cross(Vector3 c1, Vector3 h1, Quaternion q1, Vector3 c2, Vector3 h2, Quaternion q2)
    {
        var a = new[] { q1 * Vector3.right, q1 * Vector3.up, q1 * Vector3.forward };
        var b = new[] { q2 * Vector3.right, q2 * Vector3.up, q2 * Vector3.forward };
        var between = c2 - c1;
        bool Apart(Vector3 axis)
        {
            if (axis.sqrMagnitude < 1e-6f) return false;
            float r1 = Mathf.Abs(Vector3.Dot(a[0], axis)) * h1.x + Mathf.Abs(Vector3.Dot(a[1], axis)) * h1.y + Mathf.Abs(Vector3.Dot(a[2], axis)) * h1.z;
            float r2 = Mathf.Abs(Vector3.Dot(b[0], axis)) * h2.x + Mathf.Abs(Vector3.Dot(b[1], axis)) * h2.y + Mathf.Abs(Vector3.Dot(b[2], axis)) * h2.z;
            return Mathf.Abs(Vector3.Dot(between, axis)) > r1 + r2;
        }
        for (int i = 0; i < 3; i++) if (Apart(a[i]) || Apart(b[i])) return false;
        for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++) if (Apart(Vector3.Cross(a[i], b[j]))) return false;
        return true;
    }

    // Луч (с радиусом — шар, летящий по лучу): все попадания, ближние первыми
    public static List<RaycastHit> Cast(Ray ray, float radius, float distance, int mask, QueryTriggerInteraction triggers)
    {
        distance = Mathf.Min(distance, 10000f);
        Vector3 a = ray.origin, b = ray.origin + ray.direction * distance, reach = Vector3.one * radius;
        var hits = new List<RaycastHit>();
        foreach (var solid in Along(a, b, reach, mask, triggers)) if (Hit(solid, ray, radius, distance, out var hit)) hits.Add(hit);
        hits.Sort((x, y) => x.distance.CompareTo(y.distance));
        return hits;
    }

    // Длинный косой луч задевает слишком большую область, поэтому идём по нему кусками
    private static IEnumerable<Solid> Along(Vector3 a, Vector3 b, Vector3 reach, int mask, QueryTriggerInteraction triggers)
    {
        var seen = new HashSet<Solid>();
        int steps = Math.Max(1, (int)(new Vector2(b.x - a.x, b.z - a.z).magnitude / (Cell * 4f)));
        for (int i = 0; i < steps; i++)
        {
            Vector3 from = Vector3.Lerp(a, b, i / (float)steps), to = Vector3.Lerp(a, b, (i + 1) / (float)steps);
            foreach (var solid in Near(Vector3.Min(from, to) - reach, Vector3.Max(from, to) + reach, mask, triggers).ToList()) if (seen.Add(solid)) yield return solid;
        }
    }

    public static bool Hit(Solid solid, Ray ray, float radius, float distance, out RaycastHit hit)
    {
        hit = default;
        if (solid.Dirty) Measure(solid);
        var back = Quaternion.Inverse(solid.Turn);
        Vector3 origin = back * (ray.origin - solid.Center), direction = back * ray.direction, half = solid.Half + Vector3.one * radius;
        float enter = float.NegativeInfinity, leave = float.PositiveInfinity;
        int side = -1;
        for (int i = 0; i < 3; i++)
        {
            if (Mathf.Abs(direction[i]) < 1e-9f)
            {
                if (Mathf.Abs(origin[i]) > half[i]) return false;
                continue;
            }
            float one = (-half[i] - origin[i]) / direction[i], two = (half[i] - origin[i]) / direction[i];
            if (one > two) (one, two) = (two, one);
            if (one > enter)
            {
                enter = one;
                side = i;
            }
            leave = Mathf.Min(leave, two);
        }
        if (enter > leave || leave < 0f || enter > distance) return false;
        Vector3 normal;
        if (solid.Collider is MeshCollider && !solid.Part.Get("convex", false))
        {
            if (!Triangles(solid, ray, distance, out enter, out normal)) return false;
        }
        else
        {
            // луч, начатый внутри, своего ящика не видит
            if (enter < 0f || side < 0) return false;
            var local = Vector3.zero;
            local[side] = -Mathf.Sign(direction[side]);
            normal = solid.Turn * local;
        }
        hit.m_Distance = enter;
        hit.m_Point = ray.origin + ray.direction * enter - normal * radius;
        hit.m_Normal = normal;
        hit.m_Collider = solid.Part.Id;
        return true;
    }

    private static bool Triangles(Solid solid, Ray ray, float distance, out float best, out Vector3 normal)
    {
        best = distance;
        normal = Vector3.up;
        bool found = false;
        var mesh = solid.Part.Get<Mesh>("mesh");
        var points = mesh.vertices;
        int[] corners = mesh.triangles;
        Vector3 origin = solid.Place.ToLocal(ray.origin), along = solid.Place.ToLocal(ray.origin + ray.direction) - origin;
        for (int i = 0; i + 2 < corners.Length; i += 3)
        {
            Vector3 a = points[corners[i]], e1 = points[corners[i + 1]] - a, e2 = points[corners[i + 2]] - a;
            var p = Vector3.Cross(along, e2);
            float det = Vector3.Dot(e1, p);
            // видна только лицевая сторона
            if (det < 1e-9f) continue;
            var t = origin - a;
            float u = Vector3.Dot(t, p) / det;
            if (u < 0f || u > 1f) continue;
            var q = Vector3.Cross(t, e1);
            float v = Vector3.Dot(along, q) / det;
            if (v < 0f || u + v > 1f) continue;
            float at = Vector3.Dot(e2, q) / det;
            if (at < 0f || at > best) continue;
            best = at;
            normal = solid.Turn * Vector3.Cross(e1, e2).normalized;
            found = true;
        }
        return found;
    }

    public static void Ignore(Collider one, Collider two, bool ignore)
    {
        var pair = Pair(Of(one), Of(two));
        if (ignore) Ignored.Add(pair);
        else Ignored.Remove(pair);
    }

    private static (Solid, Solid) Pair(Solid a, Solid b) => a.Part.Id < b.Part.Id ? (a, b) : (b, a);

    public static Part BodyOver(Place place)
    {
        for (; place != null; place = place.Parent) foreach (var part in place.Node.Parts) if (part.Owner is Rigidbody) return part;
        return null;
    }

    // Какие слои касаются друг друга, записано в настройках физики игры
    private static uint[] ReadLayers()
    {
        var shelf = Shelves.Named("globalgamemanagers");
        var item = shelf.Items.First(i => i.Value.Kind == 55);
        for (int skip = 0; skip + 128 <= item.Value.Size; skip += 4)
        {
            var from = shelf.Read(item.Key);
            from.Skip(skip);
            var rows = Enumerable.Range(0, 32).Select(_ => (uint)from.Int()).ToArray();
            bool even = rows.Any(r => r != 0);
            for (int i = 0; i < 32 && even; i++) for (int j = 0; j < i && even; j++) even = (rows[i] >> j & 1) == (rows[j] >> i & 1);
            if (even) return rows;
        }
        throw new InvalidOperationException("the table of physics layers is not found");
    }

    private static readonly List<Solid> Close = new();

    // То же, что Near, для касаний: слой, датчик и границы проверяются раньше, чем включён ли объект
    private static void Gather(Solid mine, List<Solid> into)
    {
        int mark = ++_mark;
        uint meets = (_layers ??= ReadLayers())[mine.Part.Node.Layer];
        void Look(List<Solid> list)
        {
            foreach (var solid in list)
            {
                if (solid.Mark == mark) continue;
                solid.Mark = mark;
                if (solid == mine || !(mine.Trigger || solid.Trigger) || (meets >> solid.Part.Node.Layer & 1) == 0) continue;
                if (solid.Min.x > mine.Max.x || solid.Max.x < mine.Min.x || solid.Min.y > mine.Max.y || solid.Max.y < mine.Min.y || solid.Min.z > mine.Max.z || solid.Max.z < mine.Min.z) continue;
                if (solid.On) into.Add(solid);
            }
        }
        Look(Large);
        int x1 = Floor(mine.Min.x), x2 = Floor(mine.Max.x), z1 = Floor(mine.Min.z), z2 = Floor(mine.Max.z);
        for (int x = x1; x <= x2; x++) for (int z = z1; z <= z2; z++) if (Grid.TryGetValue((x, z), out var list)) Look(list);
    }

    // Один шаг: кто кого коснулся с прошлого раза. Зовётся после FixedUpdate, как в Unity
    public static void Step()
    {
        if (Movers.Count == 0) return;
        Settle();
        var now = new Dictionary<(Solid, Solid), int>();
        foreach (var body in Movers)
        {
            foreach (var part in body.Node.Parts)
            {
                if (part.Owner is not Collider || !All.TryGetValue(part, out var mine) || !mine.On) continue;
                Close.Clear();
                Gather(mine, Close);
                foreach (var other in Close)
                {
                    var pair = Pair(mine, other);
                    if (now.ContainsKey(pair) || BodyOver(other.Place) == body || Ignored.Contains(pair)) continue;
                    if (Cross(mine.Center, mine.Half, mine.Turn, other.Center, other.Half, other.Turn)) now[pair] = 0;
                }
            }
        }
        var before = _touching;
        _touching = now;
        foreach (var pair in now.Keys) Tell(pair, before.ContainsKey(pair) ? "OnTriggerStay" : "OnTriggerEnter");
        foreach (var pair in before.Keys) if (!now.ContainsKey(pair) && All.ContainsKey(pair.Item1.Part) && All.ContainsKey(pair.Item2.Part)) Tell(pair, "OnTriggerExit");
    }

    public static readonly List<Part> Movers = new();

    private static readonly Dictionary<(Type, string), MethodInfo> Methods = new();

    private static void Tell((Solid, Solid) pair, string what)
    {
        Tell(pair.Item1, pair.Item2, what);
        Tell(pair.Item2, pair.Item1, what);
    }

    private static void Tell(Solid to, Solid about, string what)
    {
        if (!Body.Alive(to.Part.Owner) || !Body.Alive(about.Part.Owner)) return;
        foreach (var part in to.Part.Node.Parts.ToArray())
        {
            if (part.Owner is not MonoBehaviour) continue;
            var type = part.Owner.GetType();
            if (!Methods.TryGetValue((type, what), out var method))
            {
                for (var at = type; at != null && method == null; at = at.BaseType) method = at.GetMethod(what, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, new[] { typeof(Collider) }, null);
                Methods[(type, what)] = method;
            }
            if (method == null) continue;
            try
            {
                method.Invoke(part.Owner, new object[] { about.Collider });
            }
            catch (TargetInvocationException error)
            {
                Output.Exception(error.InnerException, part.Owner);
            }
        }
    }
}

[StandsFor("UnityEngine.Collider")]
public static class ColliderStub
{
    public static bool get_enabled(Collider self) => ((Part)Body.Of(self)).Enabled;

    public static void set_enabled(Collider self, bool value) => ((Part)Body.Of(self)).Enabled = value;

    public static bool get_isTrigger(Collider self) => Body.Of(self).Get("trigger", false);

    public static void set_isTrigger(Collider self, bool value)
    {
        Body.Of(self).Set("trigger", value);
        Solids.Of(self).Trigger = value;
    }

    public static Rigidbody get_attachedRigidbody(Collider self) => Solids.BodyOver(Node.Of(self).Place)?.Owner as Rigidbody;

    public static Bounds get_bounds(Collider self) => Solids.BoundsOf(self);

    public static Vector3 ClosestPoint(Collider self, Vector3 position) => Solids.Closest(Solids.Of(self), position);

    public static RaycastHit Raycast(Collider self, Ray ray, float maxDistance, ref bool hasHit)
    {
        hasHit = Solids.Hit(Solids.Of(self), ray, 0f, maxDistance, out var hit);
        return hit;
    }
}

[StandsFor("UnityEngine.BoxCollider")]
public static class BoxColliderStub
{
    public static Vector3 get_center(BoxCollider self) => Body.Of(self).Get("center", Vector3.zero);

    public static void set_center(BoxCollider self, Vector3 value) => Shape.Put(self, "center", value);

    public static Vector3 get_size(BoxCollider self) => Body.Of(self).Get("size", Vector3.one);

    public static void set_size(BoxCollider self, Vector3 value) => Shape.Put(self, "size", value);
}

[StandsFor("UnityEngine.SphereCollider")]
public static class SphereColliderStub
{
    public static Vector3 get_center(SphereCollider self) => Body.Of(self).Get("center", Vector3.zero);

    public static void set_center(SphereCollider self, Vector3 value) => Shape.Put(self, "center", value);

    public static float get_radius(SphereCollider self) => Body.Of(self).Get("radius", 0.5f);

    public static void set_radius(SphereCollider self, float value) => Shape.Put(self, "radius", value);
}

[StandsFor("UnityEngine.CapsuleCollider")]
public static class CapsuleColliderStub
{
    public static Vector3 get_center(CapsuleCollider self) => Body.Of(self).Get("center", Vector3.zero);

    public static void set_center(CapsuleCollider self, Vector3 value) => Shape.Put(self, "center", value);

    public static float get_radius(CapsuleCollider self) => Body.Of(self).Get("radius", 0.5f);

    public static void set_radius(CapsuleCollider self, float value) => Shape.Put(self, "radius", value);

    public static float get_height(CapsuleCollider self) => Body.Of(self).Get("height", 1f);

    public static void set_height(CapsuleCollider self, float value) => Shape.Put(self, "height", value);
}

[StandsFor("UnityEngine.MeshCollider")]
public static class MeshColliderStub
{
    public static Mesh get_sharedMesh(MeshCollider self) => Body.Of(self).Get<Mesh>("mesh");

    public static void set_sharedMesh(MeshCollider self, Mesh value) => Shape.Put(self, "mesh", value);

    public static bool get_convex(MeshCollider self) => Body.Of(self).Get("convex", false);

    public static void set_convex(MeshCollider self, bool value) => Body.Of(self).Set("convex", value);
}

internal static class Shape
{
    public static void Put(Collider collider, string key, object value)
    {
        var part = (Part)Body.Of(collider);
        part.Set(key, value);
        Solids.Spoil(part);
    }
}

[StandsFor("UnityEngine.Physics")]
public static class PhysicsStub
{
    public static Vector3 get_gravity() => new(0f, -9.81f, 0f);

    public static void IgnoreCollision(Collider collider1, Collider collider2, bool ignore) => Solids.Ignore(collider1, collider2, ignore);

    public static Vector3 Query_ClosestPoint(Collider collider, Vector3 position, Quaternion rotation, Vector3 point) => Solids.Closest(Solids.Of(collider), point);

    public static RaycastHit[] Internal_RaycastAll(PhysicsScene physicsScene, Ray ray, float maxDistance, int mask, QueryTriggerInteraction queryTriggerInteraction) =>
        Solids.Cast(ray, 0f, maxDistance, mask, queryTriggerInteraction).ToArray();
}

[StandsFor("UnityEngine.PhysicsScene")]
public static class PhysicsSceneStub
{
    public static bool IsValid_Internal(PhysicsScene physicsScene) => true;

    public static bool Internal_RaycastTest(PhysicsScene physicsScene, Ray ray, float maxDistance, int layerMask, QueryTriggerInteraction queryTriggerInteraction) =>
        Solids.Cast(ray, 0f, maxDistance, layerMask, queryTriggerInteraction).Count > 0;

    public static bool Internal_Raycast(PhysicsScene physicsScene, Ray ray, float maxDistance, ref RaycastHit hit, int layerMask, QueryTriggerInteraction queryTriggerInteraction) =>
        First(Solids.Cast(ray, 0f, maxDistance, layerMask, queryTriggerInteraction), ref hit);

    public static int Internal_RaycastNonAlloc(PhysicsScene physicsScene, Ray ray, RaycastHit[] raycastHits, float maxDistance, int mask, QueryTriggerInteraction queryTriggerInteraction) =>
        Put(Solids.Cast(ray, 0f, maxDistance, mask, queryTriggerInteraction), raycastHits);

    public static bool Query_SphereCast(PhysicsScene physicsScene, Vector3 origin, float radius, Vector3 direction, float maxDistance, ref RaycastHit hitInfo, int layerMask, QueryTriggerInteraction queryTriggerInteraction) =>
        First(Solids.Cast(new Ray(origin, direction), radius, maxDistance, layerMask, queryTriggerInteraction), ref hitInfo);

    public static int Internal_SphereCastNonAlloc(PhysicsScene physicsScene, Vector3 origin, float radius, Vector3 direction, RaycastHit[] raycastHits, float maxDistance, int mask, QueryTriggerInteraction queryTriggerInteraction) =>
        Put(Solids.Cast(new Ray(origin, direction), radius, maxDistance, mask, queryTriggerInteraction), raycastHits);

    public static int OverlapBoxNonAlloc_Internal(PhysicsScene physicsScene, Vector3 center, Vector3 halfExtents, Collider[] results, Quaternion orientation, int mask, QueryTriggerInteraction queryTriggerInteraction) =>
        Solids.OverlapBox(center, halfExtents, orientation, results, mask, queryTriggerInteraction);

    public static int OverlapSphereNonAlloc_Internal(PhysicsScene physicsScene, Vector3 position, float radius, Collider[] results, int layerMask, QueryTriggerInteraction queryTriggerInteraction) =>
        Solids.OverlapSphere(position, radius, results, layerMask, queryTriggerInteraction);

    public static int OverlapCapsuleNonAlloc_Internal(PhysicsScene physicsScene, Vector3 point0, Vector3 point1, float radius, Collider[] results, int layerMask, QueryTriggerInteraction queryTriggerInteraction) =>
        Solids.OverlapCapsule(point0, point1, radius, results, layerMask, queryTriggerInteraction);

    private static bool First(List<RaycastHit> hits, ref RaycastHit hit)
    {
        if (hits.Count == 0) return false;
        hit = hits[0];
        return true;
    }

    private static int Put(List<RaycastHit> hits, RaycastHit[] into)
    {
        int count = Math.Min(hits.Count, into.Length);
        for (int i = 0; i < count; i++) into[i] = hits[i];
        return count;
    }
}
