using System;
using System.Collections.Generic;
using System.Linq;
using VoxelTycoonMP;

namespace PatchTest;

// Кодек репликации полей модов (ModFieldCodec): снимок и применение на искусственных классах.
internal static class ModFieldTests
{
    public enum Kind { A, B, C }

    public struct Point
    {
        public float X;
        public float Y;
    }

    public sealed class Entity
    {
        public int Id;
    }

    public sealed class Inner
    {
        public int N;
        public string Name;
        public List<int> Values = new();
        public Inner Self;
    }

    public sealed class Sample
    {
        public int Counter;
        public float Rate;
        public bool Flag;
        public string Title;
        public Kind Mode;
        public Point Pos;
        public int[] Numbers;
        public List<Inner> Items = new();
        public Dictionary<string, int> Map = new();
        public HashSet<int> Set = new();
        // не-leaf ключ/элемент (Guid/DateTime — структуры, не IsLeaf): кодек
        // такие коллекции не кодирует и не перестраивает — данные гостя выживают
        public Dictionary<Guid, int> GuidMap = new();
        public HashSet<DateTime> Dates = new();
        // F033, ось значений: ключи leaf, но значения-Guid дают ноль записей —
        // маркер «#n» невозможен, Apply уходит в merge и данные гостя живы;
        // смешанный object-словарь: int-значение представимо, Guid — нет
        public Dictionary<string, Guid> GuidValues = new();
        public Dictionary<string, object> ObjValues = new();
        public Inner Nested;
        public Action Callback;
        public Entity Target;
        public int? Maybe;
        public static int Total;
        public static List<string> Names = new();
    }

    private sealed class FakeRefs : IEntityRefs
    {
        public readonly Dictionary<int, Entity> Known = new();

        public bool IsEntityType(Type type) => type == typeof(Entity);

        public bool TryEncode(object value, out string text)
        {
            text = "@E" + ((Entity)value).Id;
            return true;
        }

        public bool TryDecode(Type type, string text, out object value)
        {
            value = null;
            return text.StartsWith("@E", StringComparison.Ordinal)
                && Known.TryGetValue(int.Parse(text.Substring(2)), out var entity)
                && (value = entity) != null;
        }
    }

    private static int _failed;

    public static int Run()
    {
        _failed = 0;
        var refs = new FakeRefs();
        var entity = new Entity { Id = 42 };
        refs.Known[42] = entity;

        var source = new Sample
        {
            Counter = 7,
            Rate = 1.5f,
            Flag = true,
            Title = "a.b[c]{d}#e",
            Mode = Kind.C,
            Pos = new Point { X = 1.25f, Y = -3f },
            Numbers = new[] { 4, 5, 6 },
            Nested = new Inner { N = 9, Name = "x", Values = new List<int> { 1, 2 } },
            Callback = () => { },
            Target = entity,
            Maybe = 11,
        };
        source.Items.Add(new Inner { N = 1, Name = "one", Values = new List<int> { 10 } });
        source.Items.Add(new Inner { N = 2, Name = "two" });
        source.Map["k.1"] = 100;
        source.Map["k{2}"] = 200;
        source.Set.Add(3);
        source.Set.Add(8);
        var hostGuid = Guid.NewGuid();
        var hostDate = new DateTime(2026, 10, 21, 12, 0, 0, DateTimeKind.Utc);
        source.GuidMap[hostGuid] = 1;
        source.Dates.Add(hostDate);
        var hostValueGuid = Guid.NewGuid();
        source.GuidValues["a"] = hostValueGuid;
        source.ObjValues["i"] = 5;
        source.ObjValues["g"] = hostValueGuid;
        source.Nested.Self = source.Nested;
        Sample.Total = 5;
        Sample.Names = new List<string> { "n1", "n2" };

        var entries = ModFieldCodec.Capture(source, "M0", refs);
        var staticEntries = ModFieldCodec.CaptureStatics(new[] { typeof(Sample) }, refs);

        var guestGuid = Guid.NewGuid();
        var guestDate = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var guestValueGuidA = Guid.NewGuid();
        var guestValueGuidB = Guid.NewGuid();
        var guestObjGuid = Guid.NewGuid();
        var target = new Sample
        {
            Counter = 1,
            Title = "old",
            Numbers = new[] { 0 },
            Map = { ["stale"] = 1 },
            Set = { 99 },
            GuidMap = { [guestGuid] = 77 },
            Dates = { guestDate },
            GuidValues = { ["a"] = guestValueGuidA, ["b"] = guestValueGuidB },
            ObjValues = { ["i"] = 99L, ["g"] = guestObjGuid, ["extra"] = "old" }
        };
        Sample.Total = 0;
        Sample.Names = new List<string>();
        int applied = ModFieldCodec.Apply(target, "M0", entries, refs);
        int staticApplied = ModFieldCodec.ApplyStatics(typeof(Sample).Assembly, staticEntries, refs);

        Check("fields: capture produced entries and apply used them", entries.Count > 15 && applied > 15);
        Check("fields: primitives, string with separators, enum, struct and nullable round-trip",
            target.Counter == 7 && target.Rate == 1.5f && target.Flag && target.Title == "a.b[c]{d}#e" && target.Mode == Kind.C
            && target.Pos.X == 1.25f && target.Pos.Y == -3f && target.Maybe == 11);
        Check("fields: array is replaced with the host content", target.Numbers.SequenceEqual(new[] { 4, 5, 6 }));
        Check("fields: list of nested objects round-trips", target.Items.Count == 2 && target.Items[0].Name == "one"
            && target.Items[0].Values.SequenceEqual(new[] { 10 }) && target.Items[1].N == 2);
        Check("fields: dictionary is replaced, stale keys removed, escaped keys survive",
            target.Map.Count == 2 && target.Map["k.1"] == 100 && target.Map["k{2}"] == 200 && !target.Map.ContainsKey("stale"));
        Check("fields: set is replaced", target.Set.SetEquals(new[] { 3, 8 }));
        // F033: не-leaf ключи/элементы не кодируются — ни маркера «#n» (полная
        // перестройка с Clear на госте), ни записей элементов; leaf-словарь/множество
        // выше по-прежнему перестраиваются полностью
        Check("fields: non-leaf dictionary keys yield no #n marker and no entries",
            !entries.Keys.Any(key => key.StartsWith("M0.GuidMap", StringComparison.Ordinal)));
        Check("fields: non-leaf set elements yield no #n marker and no entries",
            !entries.Keys.Any(key => key.StartsWith("M0.Dates", StringComparison.Ordinal)));
        Check("fields: guest data in non-encodable collections survives apply",
            target.GuidMap.Count == 1 && target.GuidMap.TryGetValue(guestGuid, out int guidValue) && guidValue == 77
                && target.Dates.Count == 1 && target.Dates.Contains(guestDate)
                && !target.Dates.Contains(hostDate) && !target.GuidMap.ContainsKey(hostGuid));
        // F033, ось значений (Dictionary<string,Guid>): ключи leaf, но значения-Guid
        // дают ноль записей → ни маркера «#n» (гость по нему сделал бы Clear()),
        // ни записей элементов; Apply не трогает данные гостя
        Check("fields: guid-valued dictionary yields no #n marker",
            !entries.Keys.Any(key => key.StartsWith("M0.GuidValues#n", StringComparison.Ordinal)));
        Check("fields: guid-valued dictionary yields no element entries",
            !entries.Keys.Any(key => key.StartsWith("M0.GuidValues{", StringComparison.Ordinal)));
        Check("fields: guest guid-valued dictionary survives apply",
            target.GuidValues.Count == 2
                && target.GuidValues["a"] == guestValueGuidA && target.GuidValues["b"] == guestValueGuidB
                && !target.GuidValues.ContainsValue(hostValueGuid));
        // смешанный Dictionary<string,object>: словаря без «#n» — int-запись
        // доставляется merge-веткой, гостьев Guid-значение живо
        Check("fields: mixed object dictionary has no #n marker but leaf entry present",
            !entries.Keys.Any(key => key.StartsWith("M0.ObjValues#n", StringComparison.Ordinal))
                && entries.TryGetValue("M0.ObjValues{s:i}", out string mixedInt) && mixedInt == "5");
        Check("fields: mixed object dictionary merges leaf entry, guest guid survives",
            target.ObjValues.Count == 3 && target.ObjValues["i"] is long mergedInt && mergedInt == 5L
                && target.ObjValues["g"] is Guid mergedGuid && mergedGuid == guestObjGuid
                && Equals(target.ObjValues["extra"], "old"));
        Check("fields: nested object created, self-reference does not loop", target.Nested != null && target.Nested.N == 9 && target.Nested.Name == "x");
        Check("fields: entity reference is resolved by the codec", ReferenceEquals(target.Target, entity));
        Check("fields: delegates are not captured", !entries.Keys.Any(key => key.Contains("Callback")));
        Check("fields: statics round-trip", staticApplied > 0 && Sample.Total == 5 && Sample.Names.SequenceEqual(new[] { "n1", "n2" }));

        // дельта: после изменения одного поля меняется ровно эта запись
        var before = ModFieldCodec.Capture(source, "M0", refs);
        source.Counter = 8;
        var after = ModFieldCodec.Capture(source, "M0", refs);
        var changed = after.Where(pair => !before.TryGetValue(pair.Key, out var old) || old != pair.Value).Select(pair => pair.Key).ToList();
        Check("fields: a single changed field changes a single entry", changed.Count == 1 && changed[0] == "M0.Counter");

        // null и неизвестная ссылка
        source.Nested = null;
        source.Target = null;
        var nullEntries = ModFieldCodec.Capture(source, "M0", refs);
        ModFieldCodec.Apply(target, "M0", nullEntries, refs);
        Check("fields: null references are replicated", target.Nested == null && target.Target == null);

        // предел записей: одного массива длиной 10000 достаточно, чтобы упереться в лимит (кодек не кэширует снимок)
        var big = new Sample();
        big.Numbers = Enumerable.Range(0, 10000).ToArray();
        var capped = ModFieldCodec.Capture(big, "M0", refs);
        Check("fields: entry count is capped", capped.Count <= ModFieldCodec.MaxEntries);

        Console.WriteLine(_failed == 0 ? "MODFIELDS: ALL OK" : $"MODFIELDS: {_failed} FAILED");
        return _failed;
    }

    private static void Check(string name, bool passed)
    {
        Console.WriteLine((passed ? "PASS " : "FAIL ") + name);
        if (!passed) _failed++;
    }
}
