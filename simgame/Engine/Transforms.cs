using System;
using System.Collections.Generic;
using UnityEngine;

namespace SimGame.Engine;

[StandsFor("UnityEngine.Transform")]
public static class TransformStub
{
    public static Vector3 get_position(Transform self) => Place.Of(self).WorldPosition;

    public static void set_position(Transform self, Vector3 value) => Place.Of(self).WorldPosition = value;

    public static Vector3 get_localPosition(Transform self) => Place.Of(self).Position;

    public static void set_localPosition(Transform self, Vector3 value) => Place.Of(self).Position = value;

    public static Quaternion get_rotation(Transform self) => Place.Of(self).WorldRotation;

    public static void set_rotation(Transform self, Quaternion value) => Place.Of(self).SetWorldRotation(value);

    public static Quaternion get_localRotation(Transform self) => Place.Of(self).Rotation;

    public static void set_localRotation(Transform self, Quaternion value) => Place.Of(self).Rotation = value;

    public static Vector3 get_localScale(Transform self) => Place.Of(self).Scale;

    public static void set_localScale(Transform self, Vector3 value) => Place.Of(self).Scale = value;

    public static Vector3 get_lossyScale(Transform self)
    {
        Place.Of(self).World(out _, out _, out var scale);
        return scale;
    }

    public static Matrix4x4 get_localToWorldMatrix(Transform self)
    {
        var matrix = Matrix4x4.identity;
        for (var at = Place.Of(self); at != null; at = at.Parent) matrix = Matrix4x4.TRS(at.Position, at.Rotation, at.Scale) * matrix;
        return matrix;
    }

    public static Matrix4x4 get_worldToLocalMatrix(Transform self) => Matrix4x4.Inverse(get_localToWorldMatrix(self));

    public static Transform GetParent(Transform self) => Place.Of(self).Parent?.Transform;

    public static void SetParent(Transform self, Transform parent, bool worldPositionStays) => World.SetParent(Place.Of(self), parent == null ? null : Place.Of(parent), worldPositionStays);

    public static void SetPositionAndRotation(Transform self, Vector3 position, Quaternion rotation)
    {
        var place = Place.Of(self);
        place.WorldPosition = position;
        place.SetWorldRotation(rotation);
    }

    public static void SetLocalPositionAndRotation(Transform self, Vector3 localPosition, Quaternion localRotation)
    {
        var place = Place.Of(self);
        place.Position = localPosition;
        place.Rotation = localRotation;
    }

    public static void GetPositionAndRotation(Transform self, out Vector3 position, out Quaternion rotation) => Place.Of(self).World(out position, out rotation, out _);

    public static void RotateAroundInternal(Transform self, Vector3 axis, float angle)
    {
        var place = Place.Of(self);
        place.SetWorldRotation(Quaternion.AngleAxis(angle * Mathf.Rad2Deg, axis) * place.WorldRotation);
    }

    public static void Internal_LookAt(Transform self, Vector3 worldPosition, Vector3 worldUp)
    {
        var place = Place.Of(self);
        var forward = worldPosition - place.WorldPosition;
        if (forward.sqrMagnitude > 1e-12f) place.SetWorldRotation(Quaternion.LookRotation(forward, worldUp));
    }

    public static Vector3 TransformDirection(Transform self, Vector3 direction) => Place.Of(self).WorldRotation * direction;

    public static Vector3 InverseTransformDirection(Transform self, Vector3 direction) => Quaternion.Inverse(Place.Of(self).WorldRotation) * direction;

    public static Vector3 TransformVector(Transform self, Vector3 vector)
    {
        for (var at = Place.Of(self); at != null; at = at.Parent) vector = at.Rotation * Vector3.Scale(at.Scale, vector);
        return vector;
    }

    public static Vector3 InverseTransformVector(Transform self, Vector3 vector)
    {
        var place = Place.Of(self);
        return place.ToLocal(vector + place.WorldPosition);
    }

    public static Vector3 TransformPoint(Transform self, Vector3 position) => Place.Of(self).ToWorld(position);

    public static Vector3 InverseTransformPoint(Transform self, Vector3 position) => Place.Of(self).ToLocal(position);

    public static Transform GetRoot(Transform self)
    {
        var place = Place.Of(self);
        while (place.Parent != null) place = place.Parent;
        return place.Transform;
    }

    public static int get_childCount(Transform self) => Place.Of(self).Children.Count;

    public static void DetachChildren(Transform self)
    {
        foreach (var child in Place.Of(self).Children.ToArray()) World.SetParent(child, null, true);
    }

    public static Transform GetChild(Transform self, int index)
    {
        var place = Place.Of(self);
        while (place.Node.Wild && index >= place.Children.Count) Wilds.Child(place, "Child" + place.Children.Count);
        if (index < 0 || index >= place.Children.Count) throw new UnityException("Transform child out of bounds");
        return place.Children[index].Transform;
    }

    public static void SetAsFirstSibling(Transform self) => Move(Place.Of(self), 0);

    public static void SetAsLastSibling(Transform self) => Move(Place.Of(self), int.MaxValue);

    public static void SetSiblingIndex(Transform self, int index) => Move(Place.Of(self), index);

    private static void Move(Place place, int index)
    {
        if (place.Parent == null) return;
        var list = place.Parent.Children;
        list.Remove(place);
        list.Insert(Mathf.Clamp(index, 0, list.Count), place);
    }

    public static int GetSiblingIndex(Transform self)
    {
        var place = Place.Of(self);
        return place.Parent == null ? Math.Max(0, World.Roots.IndexOf(place.Node)) : place.Parent.Children.IndexOf(place);
    }

    public static Transform FindRelativeTransformWithPath(Transform self, string path, bool isActiveOnly)
    {
        var place = Place.Of(self);
        foreach (string name in path.Split('/'))
        {
            if (name == "..")
            {
                place = place.Parent;
                if (place == null) return null;
                continue;
            }
            if (name.Length == 0) continue;
            var next = place.Children.Find(c => c.Node.Name == name);
            if (next == null && place.Node.Wild) next = Wilds.Child(place, name);
            if (next == null) return null;
            place = next;
        }
        return place.Transform;
    }

    public static bool IsChildOf(Transform self, Transform parent)
    {
        var target = Place.Of(parent);
        for (var at = Place.Of(self); at != null; at = at.Parent) if (at == target) return true;
        return false;
    }
}

[StandsFor("UnityEngine.RectTransform")]
public static class RectTransformStub
{
    public static Vector2 get_anchoredPosition(RectTransform self) => Body.Of(self).Get<Vector2>("anchored");

    public static void set_anchoredPosition(RectTransform self, Vector2 value) => Body.Of(self).Set("anchored", value);

    public static Vector2 get_anchorMin(RectTransform self) => Body.Of(self).Get("min", new Vector2(0.5f, 0.5f));

    public static void set_anchorMin(RectTransform self, Vector2 value) => Body.Of(self).Set("min", value);

    public static Vector2 get_anchorMax(RectTransform self) => Body.Of(self).Get("max", new Vector2(0.5f, 0.5f));

    public static void set_anchorMax(RectTransform self, Vector2 value) => Body.Of(self).Set("max", value);

    public static Vector2 get_pivot(RectTransform self) => Body.Of(self).Get("pivot", new Vector2(0.5f, 0.5f));

    public static void set_pivot(RectTransform self, Vector2 value) => Body.Of(self).Set("pivot", value);

    public static Vector2 get_sizeDelta(RectTransform self) => Body.Of(self).Get("size", new Vector2(100f, 100f));

    public static void set_sizeDelta(RectTransform self, Vector2 value) => Body.Of(self).Set("size", value);

    public static Rect get_rect(RectTransform self)
    {
        var size = get_sizeDelta(self);
        var pivot = get_pivot(self);
        return new Rect(-size.x * pivot.x, -size.y * pivot.y, size.x, size.y);
    }
}

[StandsFor("UnityEngine.Jobs.TransformAccessArray")]
public static class TransformListStub
{
    private static readonly Dictionary<long, List<Transform>> All = new();
    private static long _last;

    public static IntPtr Create(int capacity, int desiredJobCount)
    {
        All[++_last] = new List<Transform>(capacity);
        return (IntPtr)_last;
    }

    public static void DestroyTransformAccessArray(IntPtr transformArray) => All.Remove((long)transformArray);

    public static void SetTransforms(IntPtr transformArrayIntPtr, Transform[] transforms)
    {
        var list = All[(long)transformArrayIntPtr];
        list.Clear();
        list.AddRange(transforms);
    }

    public static void Add(IntPtr transformArrayIntPtr, Transform transform) => All[(long)transformArrayIntPtr].Add(transform);

    public static void RemoveAtSwapBack(IntPtr transformArrayIntPtr, int index)
    {
        var list = All[(long)transformArrayIntPtr];
        list[index] = list[list.Count - 1];
        list.RemoveAt(list.Count - 1);
    }

    public static int GetLength(IntPtr transformArrayIntPtr) => All[(long)transformArrayIntPtr].Count;

    public static int GetCapacity(IntPtr transformArrayIntPtr) => All[(long)transformArrayIntPtr].Capacity;

    public static void SetCapacity(IntPtr transformArrayIntPtr, int capacity) => All[(long)transformArrayIntPtr].Capacity = Math.Max(capacity, All[(long)transformArrayIntPtr].Count);

    public static Transform GetTransform(IntPtr transformArrayIntPtr, int index) => All[(long)transformArrayIntPtr][index];

    public static void SetTransform(IntPtr transformArrayIntPtr, int index, Transform transform) => All[(long)transformArrayIntPtr][index] = transform;
}
