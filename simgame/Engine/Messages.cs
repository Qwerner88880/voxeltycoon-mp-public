using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace SimGame.Engine;

// Методы, которые Unity зовёт у скрипта по имени
public sealed class Messages
{
    private static readonly Dictionary<Type, Messages> All = new();

    public Action<object> Awake, OnEnable, Start, OnDisable, OnDestroy, OnApplicationQuit, OnParentChanged, OnChildrenChanged;
    public int Order;
    public Type[] Requires;
    // то, что зовётся каждый кадр у тысяч построек: сам метод, чтобы привязать его к объекту один раз
    public MethodInfo EachFixed, Each, EachLate;

    public static Messages For(Type type)
    {
        if (All.TryGetValue(type, out var found)) return found;
        if (ScreenOnly(type)) return All[type] = new Messages { Requires = Type.EmptyTypes };
        found = new Messages
        {
            Awake = Find(type, "Awake"),
            OnEnable = Find(type, "OnEnable"),
            Start = Find(type, "Start"),
            EachFixed = Named(type, "FixedUpdate"),
            Each = Named(type, "Update"),
            EachLate = Named(type, "LateUpdate"),
            OnDisable = Find(type, "OnDisable"),
            OnDestroy = Find(type, "OnDestroy"),
            OnApplicationQuit = Find(type, "OnApplicationQuit"),
            OnParentChanged = Find(type, "OnTransformParentChanged"),
            OnChildrenChanged = Find(type, "OnTransformChildrenChanged"),
            Order = type.GetCustomAttribute<DefaultExecutionOrder>(true)?.order ?? 0,
            Requires = type.GetCustomAttributes<RequireComponent>(true).SelectMany(r => new[] { r.m_Type0, r.m_Type1, r.m_Type2 }).Where(t => t != null).ToArray(),
        };
        return All[type] = found;
    }

    private static MethodInfo Named(Type type, string name)
    {
        for (var at = type; at != null && at != typeof(MonoBehaviour); at = at.BaseType)
        {
            var method = at.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
            if (method != null) return method;
        }
        return null;
    }

    private static Action<object> Find(Type type, string name)
    {
        var method = Named(type, name);
        if (method == null) return null;
        if (method.ReturnType == typeof(void)) return (Action<object>)typeof(Messages).GetMethod(nameof(Bind), BindingFlags.Static | BindingFlags.NonPublic).MakeGenericMethod(method.DeclaringType).Invoke(null, new object[] { method });
        // Start может быть корутиной
        return target => ((MonoBehaviour)target).StartCoroutine((System.Collections.IEnumerator)method.Invoke(target, null));
    }

    private static Action<object> Bind<T>(MethodInfo method) where T : class
    {
        var call = (Action<T>)Delegate.CreateDelegate(typeof(Action<T>), method);
        return target => call((T)target);
    }

    // Счётчик кадров на экране и звуки природы: их настройки лежат в закрытых файлах, правил игры в них нет
    private static bool ScreenOnly(Type type) =>
        type.Namespace?.StartsWith("Tayx", StringComparison.Ordinal) == true || type.FullName == "VoxelTycoon.AmbientPlayer";
}
