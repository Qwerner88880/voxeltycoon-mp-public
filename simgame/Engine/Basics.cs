using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SimGame.Engine;

// Класс с таким знаком заменяет методы движка: имя и параметры те же, первым у методов объекта идёт self
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public sealed class StandsForAttribute : Attribute
{
    public StandsForAttribute(string type)
    {
        Type = type;
    }

    public string Type { get; }
}

// Сколько раз игра позвала движок там, где мы ничего не делаем: по этому списку видно, чего не хватает
public static class Missing
{
    private static int[] _hits = new int[8192];

    public static void Hit(int id)
    {
        if (id < _hits.Length) _hits[id]++;
    }

    public static IEnumerable<(string Name, int Count)> Report(string names)
    {
        string[] all = File.ReadAllLines(names);
        return all.Select((n, i) => (n, i < _hits.Length ? _hits[i] : 0)).Where(x => x.Item2 > 0).OrderByDescending(x => x.Item2);
    }
}

// Свойства движка, которые игра только записывает и читает обратно
public static class Memory
{
    private static class Of<T>
    {
        public static readonly Dictionary<string, Dictionary<long, T>> Values = new();
    }

    public static T Get<T>(IntPtr self, string key)
    {
        if (Live(self) is { } body) return body.Get<T>(key);
        lock (Of<T>.Values) return Of<T>.Values.TryGetValue(key, out var values) && values.TryGetValue((long)self, out var value) ? value : default;
    }

    public static void Set<T>(IntPtr self, string key, T value)
    {
        // у живого объекта — в нём самом: тогда значение попадёт и в его копии
        if (Live(self) is { } body)
        {
            body.Set(key, value);
            return;
        }
        lock (Of<T>.Values)
        {
            if (!Of<T>.Values.TryGetValue(key, out var values)) Of<T>.Values[key] = values = new Dictionary<long, T>();
            values[(long)self] = value;
        }
    }

    private static Body Live(IntPtr self)
    {
        if (self == IntPtr.Zero) return null;
        lock (Body.ById) return Body.ById.TryGetValue((int)self, out var owner) ? owner.__sim as Body : null;
    }
}

// Время стоит, пока его не подвинут
public static class Clock
{
    public static double Now;
    public static double Unscaled;
    public static double Fixed;
    public static float Delta;
    public static float UnscaledDelta;
    public static float FixedDelta = 0.02f;
    public static float Scale = 1f;
    public static int Frame;

    public static void Step(float seconds)
    {
        Frame++;
        UnscaledDelta = seconds;
        Delta = seconds * Scale;
        Unscaled += seconds;
        Now += Delta;
    }
}

public static class Game
{
    public static string DataPath = "";
    public static string PersistentPath = "";
    public static string Version = "";
    public static string LogFile = "";
    public static bool QuitRequested;
}

// Строки журнала игры
public static class Output
{
    private static StreamWriter _file;

    public static Action<string> Line;
    public static int Errors;

    public static void Open(string file)
    {
        _file = new StreamWriter(new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
    }

    public static void Write(string kind, string text)
    {
        lock (typeof(Output))
        {
            if (kind is "Error" or "Exception") Errors++;
            _file?.WriteLine(kind is "Log" ? text : $"{kind}: {text}");
            Line?.Invoke($"{kind}: {text}");
        }
    }

    public static void Exception(Exception error, UnityEngine.Object where = null)
    {
        UnityEngine.Debug.LogException(error is System.Reflection.TargetInvocationException { InnerException: { } inner } ? inner : error, where);
    }
}
