using System.Collections.Generic;
using UnityEngine;

namespace SimGame.Engine;

// Двумерная физика: по ней игра решает, какие склады, шахты и станции стоят рядом и обмениваются грузом
public static class Flat
{
    private sealed class Circle
    {
        public Collider2D Collider;
        public Vector2 Center;
        public float Radius;
    }

    private static readonly Dictionary<Part, Circle> Circles = new();

    public static void Add(Part part)
    {
        if (part.Owner is CircleCollider2D circle) Circles[part] = new Circle { Collider = circle };
    }

    public static void Drop(Part part) => Circles.Remove(part);

    public static void Set(CircleCollider2D self, float radius)
    {
        var part = (Part)Body.Of(self);
        part.Set("radius", radius);
        Circles[part].Radius = radius;
        // кружок склада ставят на место раньше, чем дают ему размер, и больше не двигают
        Circles[part].Center = part.Node.Place.WorldPosition;
    }

    public static int Overlap(Vector2 point, float radius, Collider2D[] results)
    {
        int count = 0;
        foreach (var circle in Circles.Values)
        {
            float reach = radius + circle.Radius;
            if ((circle.Center - point).sqrMagnitude > reach * reach || count == results.Length) continue;
            results[count++] = circle.Collider;
        }
        return count;
    }

    public static ColliderDistance2D Distance(Collider2D a, Collider2D b)
    {
        // границы открытых земель не считаем: точка всегда внутри
        float distance = -1f;
        if (a is BoxCollider2D && b is BoxCollider2D)
        {
            Vector2 apart = Node.Of(a).Place.WorldPosition - Node.Of(b).Place.WorldPosition;
            Vector2 sizes = (Body.Of(a).Get("size", Vector2.one) + Body.Of(b).Get("size", Vector2.one)) / 2f;
            float x = Mathf.Abs(apart.x) - sizes.x, y = Mathf.Abs(apart.y) - sizes.y;
            distance = x > 0f && y > 0f ? Mathf.Sqrt(x * x + y * y) : Mathf.Max(x, y);
        }
        return new ColliderDistance2D { m_Distance = distance, m_IsValid = 1 };
    }
}

[StandsFor("UnityEngine.CircleCollider2D")]
public static class CircleCollider2DStub
{
    public static float get_radius(CircleCollider2D self) => Body.Of(self).Get("radius", 0.5f);

    public static void set_radius(CircleCollider2D self, float value) => Flat.Set(self, value);
}

[StandsFor("UnityEngine.BoxCollider2D")]
public static class BoxCollider2DStub
{
    public static Vector2 get_size(BoxCollider2D self) => Body.Of(self).Get("size", Vector2.one);

    public static void set_size(BoxCollider2D self, Vector2 value) => Body.Of(self).Set("size", value);
}

[StandsFor("UnityEngine.Physics2D")]
public static class Physics2DStub
{
    public static ColliderDistance2D Distance_Internal(Collider2D colliderA, Collider2D colliderB) => Flat.Distance(colliderA, colliderB);
}

[StandsFor("UnityEngine.PhysicsScene2D")]
public static class PhysicsScene2DStub
{
    public static int OverlapCircleArray_Internal(PhysicsScene2D physicsScene, Vector2 point, float radius, ContactFilter2D contactFilter, Collider2D[] results) =>
        Flat.Overlap(point, radius, results);
}
