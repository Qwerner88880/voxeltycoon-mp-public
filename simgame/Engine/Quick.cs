using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace SimGame.Engine;

// Короткие пути для чужих библиотек: ответ тот же, что у них, только без перебора. Вставляет Patcher
public static class Quick
{
    // Общее состояние всех копий мода лежит в ячейках AppDomain. Мод читает их сотни раз за кадр, а каждое чтение в Mono — поход
    // в среду под замком; здесь те же ячейки, одни на процесс
    private static readonly ConcurrentDictionary<string, object> Slots = new();

    public static object GetData(AppDomain domain, string name) => Slots.TryGetValue(name, out object value) ? value : null;

    public static void SetData(AppDomain domain, string name, object value) => Slots[name] = value;

    // Общий журнал мод дописывает несколько раз в секунду и каждый раз открывает и закрывает файл, а антивирус после каждого закрытия
    // перечитывает его целиком: на полном прогоне это занимало ядро. Здесь файл остаётся открытым, строки так же сразу на диске
    private static readonly ConcurrentDictionary<string, FileStream> Journals = new();

    public static void AppendAllText(string path, string text)
    {
        if (!Path.GetFileName(path).StartsWith("shared-", StringComparison.Ordinal))
        {
            File.AppendAllText(path, text);
            return;
        }
        var file = Journals.GetOrAdd(path, at => new FileStream(at, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete));
        byte[] bytes = new UTF8Encoding(false).GetBytes(text);
        lock (file)
        {
            file.Write(bytes, 0, bytes.Length);
            file.Flush();
        }
    }

    // AccessTools.TypeByName из Harmony перебирает все типы всех сборок; сборка же находит свой тип по имени сразу
    public static Type TypeByName(string name)
    {
        var type = Type.GetType(name, false);
        if (type != null) return type;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            // как и Harmony, который пропускает сборки студии
            if (assembly.FullName.StartsWith("Microsoft.VisualStudio", StringComparison.Ordinal)) continue;
            type = assembly.GetType(name, false);
            if (type != null) return type;
        }
        return null;
    }
}
