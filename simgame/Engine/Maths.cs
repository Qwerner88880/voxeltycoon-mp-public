using System;
using UnityEngine;

namespace SimGame.Engine;

[StandsFor("UnityEngine.Quaternion")]
public static class QuaternionStub
{
    public static Quaternion FromToRotation(Vector3 fromDirection, Vector3 toDirection)
    {
        var a = fromDirection.normalized;
        var b = toDirection.normalized;
        float dot = Vector3.Dot(a, b);
        if (dot > 0.999999f) return Quaternion.identity;
        if (dot < -0.999999f)
        {
            var axis = Vector3.Cross(Vector3.right, a);
            if (axis.sqrMagnitude < 1e-6f) axis = Vector3.Cross(Vector3.up, a);
            return AngleAxis(180f, axis);
        }
        var cross = Vector3.Cross(a, b);
        return Quaternion.Normalize(new Quaternion(cross.x, cross.y, cross.z, 1f + dot));
    }

    public static Quaternion Inverse(Quaternion rotation) => new(-rotation.x, -rotation.y, -rotation.z, rotation.w);

    public static Quaternion Slerp(Quaternion a, Quaternion b, float t) => SlerpUnclamped(a, b, Mathf.Clamp01(t));

    public static Quaternion SlerpUnclamped(Quaternion a, Quaternion b, float t)
    {
        float dot = Quaternion.Dot(a, b);
        if (dot < 0f)
        {
            b = new Quaternion(-b.x, -b.y, -b.z, -b.w);
            dot = -dot;
        }
        if (dot >= 0.95f) return LerpUnclamped(a, b, t);
        float angle = MathF.Acos(dot);
        float sin = 1f / MathF.Sin(angle);
        float from = MathF.Sin(angle * (1f - t)) * sin;
        float to = MathF.Sin(angle * t) * sin;
        return new Quaternion(a.x * from + b.x * to, a.y * from + b.y * to, a.z * from + b.z * to, a.w * from + b.w * to);
    }

    public static Quaternion Lerp(Quaternion a, Quaternion b, float t) => LerpUnclamped(a, b, Mathf.Clamp01(t));

    public static Quaternion LerpUnclamped(Quaternion a, Quaternion b, float t)
    {
        float sign = Quaternion.Dot(a, b) < 0f ? -1f : 1f;
        float from = 1f - t;
        return Quaternion.Normalize(new Quaternion(a.x * from + b.x * sign * t, a.y * from + b.y * sign * t, a.z * from + b.z * sign * t, a.w * from + b.w * sign * t));
    }

    public static Quaternion Internal_FromEulerRad(Vector3 euler)
    {
        float sx = MathF.Sin(euler.x * 0.5f), cx = MathF.Cos(euler.x * 0.5f);
        float sy = MathF.Sin(euler.y * 0.5f), cy = MathF.Cos(euler.y * 0.5f);
        float sz = MathF.Sin(euler.z * 0.5f), cz = MathF.Cos(euler.z * 0.5f);
        var x = new Quaternion(sx, 0f, 0f, cx);
        var y = new Quaternion(0f, sy, 0f, cy);
        var z = new Quaternion(0f, 0f, sz, cz);
        return y * x * z;
    }

    public static Vector3 Internal_ToEulerRad(Quaternion rotation)
    {
        var q = Quaternion.Normalize(rotation);
        float m12 = 2f * (q.y * q.z - q.x * q.w);
        float x = MathF.Asin(Mathf.Clamp(-m12, -1f, 1f));
        if (Math.Abs(m12) < 0.99999f)
        {
            float y = MathF.Atan2(2f * (q.x * q.z + q.y * q.w), 1f - 2f * (q.x * q.x + q.y * q.y));
            float z = MathF.Atan2(2f * (q.x * q.y + q.z * q.w), 1f - 2f * (q.x * q.x + q.z * q.z));
            return new Vector3(x, y, z);
        }
        return new Vector3(x, MathF.Atan2(-2f * (q.x * q.z - q.y * q.w), 1f - 2f * (q.y * q.y + q.z * q.z)), 0f);
    }

    public static void Internal_ToAxisAngleRad(Quaternion q, out Vector3 axis, out float angle)
    {
        q = Quaternion.Normalize(q);
        angle = 2f * MathF.Acos(Mathf.Clamp(q.w, -1f, 1f));
        float s = MathF.Sqrt(Math.Max(0f, 1f - q.w * q.w));
        axis = s < 1e-5f ? Vector3.right : new Vector3(q.x / s, q.y / s, q.z / s);
    }

    public static Quaternion AngleAxis(float angle, Vector3 axis)
    {
        float length = axis.magnitude;
        if (length < 1e-6f) return Quaternion.identity;
        float half = angle * Mathf.Deg2Rad * 0.5f;
        float s = MathF.Sin(half) / length;
        return new Quaternion(axis.x * s, axis.y * s, axis.z * s, MathF.Cos(half));
    }

    public static Quaternion LookRotation(Vector3 forward, Vector3 upwards)
    {
        float length = forward.magnitude;
        if (length < 1e-5f) return Quaternion.identity;
        var z = forward / length;
        var x = Vector3.Cross(upwards, z);
        float side = x.magnitude;
        if (side < 1e-5f) return FromToRotation(Vector3.forward, z);
        x /= side;
        var y = Vector3.Cross(z, x);
        return FromAxes(x, y, z);
    }

    internal static Quaternion FromAxes(Vector3 x, Vector3 y, Vector3 z)
    {
        float trace = x.x + y.y + z.z;
        if (trace > 0f)
        {
            float s = MathF.Sqrt(trace + 1f);
            float half = 0.5f / s;
            return new Quaternion((y.z - z.y) * half, (z.x - x.z) * half, (x.y - y.x) * half, s * 0.5f);
        }
        if (x.x >= y.y && x.x >= z.z)
        {
            float s = MathF.Sqrt(1f + x.x - y.y - z.z);
            float half = 0.5f / s;
            return new Quaternion(0.5f * s, (x.y + y.x) * half, (x.z + z.x) * half, (y.z - z.y) * half);
        }
        if (y.y > z.z)
        {
            float s = MathF.Sqrt(1f + y.y - x.x - z.z);
            float half = 0.5f / s;
            return new Quaternion((y.x + x.y) * half, 0.5f * s, (z.y + y.z) * half, (z.x - x.z) * half);
        }
        float last = MathF.Sqrt(1f + z.z - x.x - y.y);
        float part = 0.5f / last;
        return new Quaternion((z.x + x.z) * part, (z.y + y.z) * part, 0.5f * last, (x.y - y.x) * part);
    }
}

[StandsFor("UnityEngine.Matrix4x4")]
public static class MatrixStub
{
    public static Matrix4x4 TRS(Vector3 pos, Quaternion q, Vector3 s)
    {
        var x = q * Vector3.right * s.x;
        var y = q * Vector3.up * s.y;
        var z = q * Vector3.forward * s.z;
        return new Matrix4x4(new Vector4(x.x, x.y, x.z, 0f), new Vector4(y.x, y.y, y.z, 0f), new Vector4(z.x, z.y, z.z, 0f), new Vector4(pos.x, pos.y, pos.z, 1f));
    }

    public static Matrix4x4 Transpose(Matrix4x4 m)
    {
        var r = default(Matrix4x4);
        for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) r[i, j] = m[j, i];
        return r;
    }

    public static Matrix4x4 Inverse(Matrix4x4 m)
    {
        // Гаусс с выбором главного элемента, в double: матрицы тут только аффинные и проекции
        var a = new double[4, 8];
        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 4; j++) a[i, j] = m[i, j];
            a[i, 4 + i] = 1.0;
        }
        for (int c = 0; c < 4; c++)
        {
            int best = c;
            for (int i = c + 1; i < 4; i++) if (Math.Abs(a[i, c]) > Math.Abs(a[best, c])) best = i;
            if (Math.Abs(a[best, c]) < 1e-12) return Matrix4x4.zero;
            for (int j = 0; j < 8; j++) (a[c, j], a[best, j]) = (a[best, j], a[c, j]);
            double lead = a[c, c];
            for (int j = 0; j < 8; j++) a[c, j] /= lead;
            for (int i = 0; i < 4; i++)
            {
                if (i == c) continue;
                double by = a[i, c];
                for (int j = 0; j < 8; j++) a[i, j] -= by * a[c, j];
            }
        }
        var r = default(Matrix4x4);
        for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) r[i, j] = (float)a[i, 4 + j];
        return r;
    }

    public static float GetDeterminant(ref Matrix4x4 self) => 1f;

    public static Matrix4x4 Perspective(float fov, float aspect, float zNear, float zFar)
    {
        float y = 1f / MathF.Tan(fov * Mathf.Deg2Rad * 0.5f);
        var m = default(Matrix4x4);
        m.m00 = y / aspect;
        m.m11 = y;
        m.m22 = -(zFar + zNear) / (zFar - zNear);
        m.m23 = -2f * zFar * zNear / (zFar - zNear);
        m.m32 = -1f;
        return m;
    }

    public static Matrix4x4 Ortho(float left, float right, float bottom, float top, float zNear, float zFar)
    {
        var m = Matrix4x4.identity;
        m.m00 = 2f / (right - left);
        m.m11 = 2f / (top - bottom);
        m.m22 = -2f / (zFar - zNear);
        m.m03 = -(right + left) / (right - left);
        m.m13 = -(top + bottom) / (top - bottom);
        m.m23 = -(zFar + zNear) / (zFar - zNear);
        return m;
    }
}

// Тот же генератор, что у Unity (xorshift128): одно зерно даёт те же числа, что в игре
[StandsFor("UnityEngine.Random")]
public static class RandomStub
{
    private static uint _a = 1, _b = 1812433254, _c = 1900727105, _d = 1208447044;

    public static void InitState(int seed)
    {
        _a = (uint)seed;
        _b = _a * 1812433253 + 1;
        _c = _b * 1812433253 + 1;
        _d = _c * 1812433253 + 1;
    }

    private static uint Next()
    {
        uint t = _a ^ (_a << 11);
        _a = _b;
        _b = _c;
        _c = _d;
        return _d = _d ^ (_d >> 19) ^ t ^ (t >> 8);
    }

    public static float get_value() => (Next() & 0x7FFFFF) * (1f / 8388607f);

    public static float Range(float minInclusive, float maxInclusive)
    {
        float t = get_value();
        return t * minInclusive + (1f - t) * maxInclusive;
    }

    public static int RandomRangeInt(int minInclusive, int maxExclusive)
    {
        if (minInclusive < maxExclusive) return (int)(Next() % (uint)(maxExclusive - minInclusive)) + minInclusive;
        return minInclusive > maxExclusive ? minInclusive - (int)(Next() % (uint)(minInclusive - maxExclusive)) : minInclusive;
    }

    public static UnityEngine.Random.State get_state() => new() { s0 = (int)_a, s1 = (int)_b, s2 = (int)_c, s3 = (int)_d };

    public static void set_state(UnityEngine.Random.State value) => (_a, _b, _c, _d) = ((uint)value.s0, (uint)value.s1, (uint)value.s2, (uint)value.s3);

    public static Vector3 get_onUnitSphere()
    {
        float z = Range(-1f, 1f);
        float angle = Range(0f, Mathf.PI * 2f);
        float r = MathF.Sqrt(Math.Max(0f, 1f - z * z));
        return new Vector3(r * MathF.Cos(angle), r * MathF.Sin(angle), z);
    }

    public static Vector3 get_insideUnitSphere() => get_onUnitSphere() * MathF.Pow(get_value(), 1f / 3f);

    public static void GetRandomUnitCircle(out Vector2 output)
    {
        float angle = Range(0f, Mathf.PI * 2f);
        output = new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * MathF.Sqrt(get_value());
    }
}

[StandsFor("UnityEngine.Bounds")]
public static class BoundsStub
{
    public static bool Contains(ref Bounds self, Vector3 point) => point.x >= self.min.x && point.x <= self.max.x && point.y >= self.min.y && point.y <= self.max.y && point.z >= self.min.z && point.z <= self.max.z;

    public static Vector3 ClosestPoint(ref Bounds self, Vector3 point) => Vector3.Min(Vector3.Max(point, self.min), self.max);

    public static float SqrDistance(ref Bounds self, Vector3 point) => (ClosestPoint(ref self, point) - point).sqrMagnitude;

    public static bool IntersectRayAABB(Ray ray, Bounds bounds, out float dist)
    {
        float near = float.NegativeInfinity, far = float.PositiveInfinity;
        dist = 0f;
        for (int i = 0; i < 3; i++)
        {
            float from = ray.origin[i], along = ray.direction[i];
            if (Math.Abs(along) < 1e-8f)
            {
                if (from < bounds.min[i] || from > bounds.max[i]) return false;
                continue;
            }
            float a = (bounds.min[i] - from) / along, b = (bounds.max[i] - from) / along;
            near = Math.Max(near, Math.Min(a, b));
            far = Math.Min(far, Math.Max(a, b));
        }
        if (near > far || far < 0f) return false;
        dist = near;
        return true;
    }
}

[StandsFor("UnityEngine.Mathf")]
public static class MathfStub
{
    private static readonly int[] Order =
    {
        151, 160, 137, 91, 90, 15, 131, 13, 201, 95, 96, 53, 194, 233, 7, 225, 140, 36, 103, 30, 69, 142, 8, 99, 37, 240, 21, 10, 23, 190, 6, 148,
        247, 120, 234, 75, 0, 26, 197, 62, 94, 252, 219, 203, 117, 35, 11, 32, 57, 177, 33, 88, 237, 149, 56, 87, 174, 20, 125, 136, 171, 168, 68, 175,
        74, 165, 71, 134, 139, 48, 27, 166, 77, 146, 158, 231, 83, 111, 229, 122, 60, 211, 133, 230, 220, 105, 92, 41, 55, 46, 245, 40, 244, 102, 143, 54,
        65, 25, 63, 161, 1, 216, 80, 73, 209, 76, 132, 187, 208, 89, 18, 169, 200, 196, 135, 130, 116, 188, 159, 86, 164, 100, 109, 198, 173, 186, 3, 64,
        52, 217, 226, 250, 124, 123, 5, 202, 38, 147, 118, 126, 255, 82, 85, 212, 207, 206, 59, 227, 47, 16, 58, 17, 182, 189, 28, 42, 223, 183, 170, 213,
        119, 248, 152, 2, 44, 154, 163, 70, 221, 153, 101, 155, 167, 43, 172, 9, 129, 22, 39, 253, 19, 98, 108, 110, 79, 113, 224, 232, 178, 185, 112, 104,
        218, 246, 97, 228, 251, 34, 242, 193, 238, 210, 144, 12, 191, 179, 162, 241, 81, 51, 145, 235, 249, 14, 239, 107, 49, 192, 214, 31, 181, 199, 106, 157,
        184, 84, 204, 176, 115, 121, 50, 45, 127, 4, 150, 254, 138, 236, 205, 93, 222, 114, 67, 29, 24, 72, 243, 141, 128, 195, 78, 66, 215, 61, 156, 180,
    };

    private static float Fade(float t) => t * t * t * (t * (t * 6f - 15f) + 10f);

    private static float Slope(int hash, float x, float y)
    {
        int h = hash & 15;
        float u = h < 8 ? x : y;
        float v = h < 4 ? y : h is 12 or 14 ? x : 0f;
        return ((h & 1) == 0 ? u : -u) + ((h & 2) == 0 ? v : -v);
    }

    public static float PerlinNoise(float x, float y)
    {
        x = Math.Abs(x);
        y = Math.Abs(y);
        int xi = (int)x & 255, yi = (int)y & 255;
        x -= (int)x;
        y -= (int)y;
        float u = Fade(Math.Min(x, 1f)), v = Fade(Math.Min(y, 1f));
        int P(int i) => Order[i & 255];
        int a = P(xi) + yi, b = P(xi + 1) + yi;
        float one = Mathf.Lerp(Slope(P(P(a)), x, y), Slope(P(P(b)), x - 1f, y), u);
        float two = Mathf.Lerp(Slope(P(P(a + 1)), x, y - 1f), Slope(P(P(b + 1)), x - 1f, y - 1f), u);
        return (Mathf.Lerp(one, two, v) + 0.69f) / 1.483f;
    }

    public static float GammaToLinearSpace(float value) => value <= 0.04045f ? value / 12.92f : value < 1f ? MathF.Pow((value + 0.055f) / 1.055f, 2.4f) : MathF.Pow(value, 2.2f);

    public static float LinearToGammaSpace(float value) => value <= 0f ? 0f : value <= 0.0031308f ? 12.92f * value : value < 1f ? 1.055f * MathF.Pow(value, 0.4166667f) - 0.055f : MathF.Pow(value, 0.45454545f);

    public static ushort FloatToHalf(float val) => Half.Pack(val);

    public static float HalfToFloat(ushort val) => Half.Unpack(val);
}

// Кривые: между ключами идёт та же кубическая кривая, что у Unity
[StandsFor("UnityEngine.AnimationCurve")]
public static class CurveStub
{
    private sealed class Data
    {
        public Keyframe[] Keys;
        public WrapMode Before = WrapMode.ClampForever, After = WrapMode.ClampForever;
    }

    private static readonly System.Collections.Generic.Dictionary<long, Data> All = new();
    private static long _last;

    private static Data Of(AnimationCurve self)
    {
        lock (All) return All[(long)self.m_Ptr];
    }

    public static IntPtr Internal_Create(Keyframe[] keys)
    {
        var data = new Data { Keys = Sorted(keys) };
        lock (All)
        {
            All[++_last] = data;
            return (IntPtr)_last;
        }
    }

    private static Keyframe[] Sorted(Keyframe[] keys)
    {
        var copy = keys == null ? Array.Empty<Keyframe>() : (Keyframe[])keys.Clone();
        Array.Sort(copy, (a, b) => a.time.CompareTo(b.time));
        return copy;
    }

    public static void Internal_Destroy(IntPtr ptr)
    {
        lock (All) All.Remove((long)ptr);
    }

    public static int get_length(AnimationCurve self) => Of(self).Keys.Length;

    public static void SetKeys(AnimationCurve self, Keyframe[] keys) => Of(self).Keys = Sorted(keys);

    public static Keyframe[] GetKeys(AnimationCurve self) => (Keyframe[])Of(self).Keys.Clone();

    public static Keyframe GetKey(AnimationCurve self, int index) => Of(self).Keys[index];

    public static int AddKey_Internal(AnimationCurve self, Keyframe key)
    {
        var data = Of(self);
        if (Array.Exists(data.Keys, k => k.time == key.time)) return -1;
        var keys = new Keyframe[data.Keys.Length + 1];
        data.Keys.CopyTo(keys, 0);
        keys[keys.Length - 1] = key;
        data.Keys = Sorted(keys);
        return Array.FindIndex(data.Keys, k => k.time == key.time);
    }

    public static int AddKey(AnimationCurve self, float time, float value)
    {
        int index = AddKey_Internal(self, new Keyframe(time, value));
        if (index >= 0) SmoothTangents(self, index, 0f);
        return index;
    }

    public static int MoveKey(AnimationCurve self, int index, Keyframe key)
    {
        var data = Of(self);
        data.Keys[index] = key;
        data.Keys = Sorted(data.Keys);
        return Array.FindIndex(data.Keys, k => k.time == key.time);
    }

    public static void RemoveKey(AnimationCurve self, int index)
    {
        var list = new System.Collections.Generic.List<Keyframe>(Of(self).Keys);
        list.RemoveAt(index);
        Of(self).Keys = list.ToArray();
    }

    public static void ClearKeys(AnimationCurve self) => Of(self).Keys = Array.Empty<Keyframe>();

    public static void SmoothTangents(AnimationCurve self, int index, float weight)
    {
        var keys = Of(self).Keys;
        float Slope(int a, int b) => (keys[b].value - keys[a].value) / (keys[b].time - keys[a].time);
        if (keys.Length < 2) return;
        float left = index > 0 ? Slope(index - 1, index) : Slope(index, index + 1);
        float right = index < keys.Length - 1 ? Slope(index, index + 1) : left;
        keys[index].inTangent = keys[index].outTangent = left * (0.5f + weight * 0.5f) + right * (0.5f - weight * 0.5f);
    }

    public static WrapMode get_preWrapMode(AnimationCurve self) => Of(self).Before;

    public static void set_preWrapMode(AnimationCurve self, WrapMode value) => Of(self).Before = value;

    public static WrapMode get_postWrapMode(AnimationCurve self) => Of(self).After;

    public static void set_postWrapMode(AnimationCurve self, WrapMode value) => Of(self).After = value;

    public static float Evaluate(AnimationCurve self, float time)
    {
        var data = Of(self);
        var keys = data.Keys;
        if (keys.Length == 0) return 0f;
        float first = keys[0].time, last = keys[keys.Length - 1].time, span = last - first;
        if (span <= 0f) return keys[0].value;
        if (time < first) time = data.Before switch { WrapMode.Loop => last - (first - time) % span, WrapMode.PingPong => first + Mathf.PingPong(first - time, span), _ => first };
        else if (time > last) time = data.After switch { WrapMode.Loop => first + (time - first) % span, WrapMode.PingPong => first + Mathf.PingPong(time - first, span), _ => last };
        if (time >= last) return keys[keys.Length - 1].value;
        int i = 0;
        while (i < keys.Length - 2 && keys[i + 1].time <= time) i++;
        var a = keys[i];
        var b = keys[i + 1];
        float length = b.time - a.time;
        if (float.IsInfinity(a.outTangent) || float.IsInfinity(b.inTangent)) return a.value;
        float t = (time - a.time) / length, t2 = t * t, t3 = t2 * t;
        return (2f * t3 - 3f * t2 + 1f) * a.value + (t3 - 2f * t2 + t) * length * a.outTangent + (t3 - t2) * length * b.inTangent + (-2f * t3 + 3f * t2) * b.value;
    }
}
