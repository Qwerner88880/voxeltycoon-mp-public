using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;

namespace SimTest;

/// <summary>Запись результатов. На диск уходит потоком, в памяти — только последние строки и общий отпечаток.
/// Времени компьютера и путей здесь нет: одинаковые запуски дают одинаковый файл.</summary>
internal sealed class Trace : IDisposable
{
    public const int TailLength = 50;

    private static readonly JsonWriterOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    private readonly Queue<string> _tail = new();

    private readonly StreamWriter _file;

    private long _event;

    private long _now;

    public Trace(string path)
    {
        if (path != null)
        {
            _file = Files.Create(path);
        }
    }

    public long Lines { get; private set; }

    public IReadOnlyCollection<string> Tail => _tail;

    /// <summary>Отпечаток всей записи; читать после Dispose.</summary>
    public string LastHash { get; private set; }

    public long Event => _event;

    public void Step(long number, long now)
    {
        _event = number;
        _now = now;
    }

    public void Write(string what, params (string Name, object Value)[] fields)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, Options))
        {
            json.WriteStartObject();
            json.WriteNumber("event", _event);
            json.WriteNumber("atMs", _now);
            json.WriteString("what", what);
            foreach (var (name, value) in fields)
            {
                switch (value)
                {
                    case null: json.WriteNull(name); break;
                    case bool flag: json.WriteBoolean(name, flag); break;
                    case int number: json.WriteNumber(name, number); break;
                    case long number: json.WriteNumber(name, number); break;
                    case string text: json.WriteString(name, text); break;
                    default: throw new ArgumentException($"{name}: {value.GetType().Name} has no fixed text form");
                }
            }
            json.WriteEndObject();
        }
        string line = Encoding.UTF8.GetString(buffer.ToArray());
        _hash.AppendData(Encoding.UTF8.GetBytes(line + "\n"));
        _file?.WriteLine(line);
        Lines++;
        _tail.Enqueue(line);
        if (_tail.Count > TailLength)
        {
            _tail.Dequeue();
        }
    }

    public void Dispose()
    {
        _file?.Dispose();
        LastHash = Convert.ToHexString(_hash.GetHashAndReset());
        _hash.Dispose();
    }
}

internal static class Files
{
    public static StreamWriter Create(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
        return new StreamWriter(path, false, new UTF8Encoding(false)) { NewLine = "\n" };
    }

    public static void Write(string path, string text)
    {
        using var file = Create(path);
        file.Write(text);
    }
}
