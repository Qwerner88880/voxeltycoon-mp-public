using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using VoxelTycoon;

namespace PatchTest;

// Пустой мир без Unity: менеджеры игры есть, а зданий, машин, маршрутов и городов в них нет.
// Снимает EconRegionLabTests.Cleanup().
internal static class EmptyWorld
{
    private const BindingFlags Own = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    public static T Install<T>() where T : class
    {
        var manager = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        for (var type = typeof(T); type != typeof(object); type = type.BaseType)
        {
            foreach (var field in type.GetFields(Own))
            {
                var kind = field.FieldType;
                // обычные коллекции создаются пустыми, всё остальное остаётся null
                if (kind.IsClass && !kind.IsAbstract && typeof(System.Collections.IEnumerable).IsAssignableFrom(kind) | kind.Name.StartsWith("UniqueList")
                    && kind.IsGenericType && kind.GetConstructor(Type.EmptyTypes) != null)
                {
                    EconRegionLabTests.SetInstanceField(field, manager, Activator.CreateInstance(kind));
                }
            }
        }
        bool lazy = typeof(T).BaseType!.Name.StartsWith("LazyManager") || typeof(T).BaseType.Name.StartsWith("TrackManager");
        var holder = (lazy ? typeof(LazyManager<>) : typeof(Manager<>)).MakeGenericType(typeof(T));
        EconRegionLabTests.Inject(EconRegionLabTests.Field(holder, lazy ? "_current" : "<Current>k__BackingField"), manager);
        return manager;
    }
}
