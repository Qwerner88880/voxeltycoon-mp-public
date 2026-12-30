using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Храповик статического состояния: изменяемые static-поля мода перечислены в
// tools/static_state_baseline.txt. Новое поле, которого там нет, роняет тест: его надо либо
// сбросить в ModEntry.ResetStaticSessionState / Reset() подсистемы, либо осознанно добавить в
// список (`--statics --update`). Данные одного мира класть в WorldData<T>: старт мира очищает их
// сам, и в списке им не место. Так забытое поле не начнёт молча течь в следующую сессию.
internal static class StaticStateTests
{
    public static int Run(bool update)
    {
        string root = FindRoot();
        string baselinePath = Path.Combine(root, "tools", "static_state_baseline.txt");
        var current = Collect();
        // Без файла храповик молча пересоздавал бы базу из текущего состояния и
        // возвращал 0 — новое поле больше никого не роняло. База возвращается только
        // явным --update — он же создаёт файл, если тот утерян (иначе подсказка об
        // --update вела в тупик: update без файла тоже возвращал 1 и ничего не писал)
        if (!File.Exists(baselinePath) && !update)
        {
            Console.WriteLine("STATICS: FAIL — файл базы отсутствует: " + baselinePath
                + " (вернуть его из репозитория либо осознанно выполнить --statics --update)");
            return 1;
        }
        if (update)
        {
            File.WriteAllLines(baselinePath, current);
            Console.WriteLine($"STATICS: baseline written ({current.Count} fields)");
            return 0;
        }
        var baseline = new HashSet<string>(File.ReadAllLines(baselinePath).Where(line => line.Length > 0), StringComparer.Ordinal);
        var added = current.Where(name => !baseline.Contains(name)).ToList();
        var removed = baseline.Where(name => !current.Contains(name)).ToList();
        foreach (string name in added)
        {
            Console.WriteLine("FAIL new mutable static field: " + name);
        }
        if (added.Count > 0)
        {
            Console.WriteLine("note: данные мира — в WorldData<T>, данные партии — со сбросом в ResetStaticSessionState");
        }
        if (removed.Count > 0)
        {
            Console.WriteLine($"note: {removed.Count} baseline entries no longer exist (run --statics --update to shrink the list)");
        }
        Console.WriteLine(added.Count == 0 ? $"STATICS: ALL OK ({current.Count} fields, baseline {baseline.Count})" : $"STATICS: {added.Count} NEW");
        return added.Count == 0 ? 0 : 1;
    }

    private static List<string> Collect()
    {
        var assembly = typeof(ModEntry).Assembly;
        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var type in assembly.GetTypes())
        {
            if (type.Namespace == null || !type.Namespace.StartsWith("VoxelTycoonMP", StringComparison.Ordinal))
            {
                continue;
            }
            if (type.Name.StartsWith("<", StringComparison.Ordinal))
            {
                continue;
            }
            foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (field.IsLiteral || field.Name.StartsWith("<>", StringComparison.Ordinal) || field.Name.Contains("CachedAnonymousMethodDelegate"))
                {
                    continue;
                }
                if (typeof(WorldData).IsAssignableFrom(field.FieldType) && field.IsInitOnly)
                {
                    continue;
                }
                bool mutableCollection = field.FieldType.IsArray || IsCollection(field.FieldType);
                // init-only уже покрывает и enum: IsCollection для enum всегда false, отдельной ветки не требуется.
                // static readonly ссылочного мутабельного типа храповик видит: объект под ссылкой
                // живёт весь процесс (буферы, Stopwatch, связные списки) и течёт между сессиями
                // так же, как переприсваиваемое поле. Не учитывать только заведомо неизменяемые:
                // значимые типы (неизменяемая копия), string, object-заглушки локов, кэши
                // отражения (MemberInfo и наследники, включая Type) и делегаты.
                if (field.IsInitOnly && !mutableCollection
                    && (field.FieldType.IsValueType || IsImmutableReference(field.FieldType)))
                {
                    continue;
                }
                result.Add($"{type.FullName}.{field.Name}");
            }
        }
        return result.ToList();
    }

    private static bool IsImmutableReference(Type type)
    {
        return type == typeof(string)
            || type == typeof(object)
            || typeof(Delegate).IsAssignableFrom(type)
            || typeof(MemberInfo).IsAssignableFrom(type);
    }

    private static bool IsCollection(Type type)
    {
        if (type == typeof(string) || type.IsPrimitive || type.IsEnum)
        {
            return false;
        }
        if (type.IsGenericType)
        {
            string name = type.GetGenericTypeDefinition().Name;
            return name.StartsWith("Dictionary", StringComparison.Ordinal)
                || name.StartsWith("List", StringComparison.Ordinal)
                || name.StartsWith("HashSet", StringComparison.Ordinal)
                || name.StartsWith("Queue", StringComparison.Ordinal)
                || name.StartsWith("Stack", StringComparison.Ordinal)
                || name.StartsWith("Concurrent", StringComparison.Ordinal)
                || name.StartsWith("SortedSet", StringComparison.Ordinal)
                || name.StartsWith("SortedDictionary", StringComparison.Ordinal);
        }
        return false;
    }

    private static string FindRoot()
    {
        string folder = AppContext.BaseDirectory;
        while (folder != null)
        {
            if (File.Exists(Path.Combine(folder, "tools", "verify_all.cmd")))
            {
                return folder;
            }
            folder = Path.GetDirectoryName(folder);
        }
        throw new InvalidOperationException("repo root not found");
    }
}
