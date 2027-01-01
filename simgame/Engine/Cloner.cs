using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SimGame.Engine;

// Instantiate: копия дерева объектов. Поля копируются по правилам Unity — открытые и [SerializeField]
public static class Cloner
{
    private static readonly Dictionary<Type, FieldInfo[]> Fields = new();

    public static Object Clone(Object source, Action<Place> put = null)
    {
        if (!Body.Alive(source)) throw new ArgumentException("The Object you want to instantiate is null.");
        var map = new Dictionary<Object, Object>();
        if (source is GameObject or Component)
        {
            var node = source is GameObject go ? Node.Of(go) : Node.Of((Component)source);
            var copy = Tree(node, map);
            copy.Name = node.Name + "(Clone)";
            lock (World.Roots) World.Roots.Add(copy);
            foreach (var pair in map) if (pair.Key is Component) CopyFields(pair.Key, pair.Value, map);
            if (node.Wild) foreach (var grown in new List<Object>(map.Values)) if (grown is Component part) Wilds.Fill(part);
            put?.Invoke(copy.Place);
            World.WakeTree(copy);
            return map[source];
        }
        var made = (Object)FormatterServices.GetUninitializedObject(source.GetType());
        var body = Body.Of(source).Copy();
        Body.Attach(made, body);
        body.Name += "(Clone)";
        map[source] = made;
        if (source is ScriptableObject)
        {
            CopyFields(source, made, map);
            Messages.For(made.GetType()).Awake?.Invoke(made);
            Messages.For(made.GetType()).OnEnable?.Invoke(made);
        }
        return made;
    }

    private static Node Tree(Node source, Dictionary<Object, Object> map)
    {
        var o = (GameObject)FormatterServices.GetUninitializedObject(typeof(GameObject));
        var node = Body.Attach(o, new Node { Name = source.Name, Active = source.Active, Layer = source.Layer, Tag = source.Tag, Wild = source.Wild });
        map[source.Owner] = o;
        foreach (var part in source.Parts)
        {
            if (part is Place from)
            {
                var transform = (Transform)FormatterServices.GetUninitializedObject(part.Owner.GetType());
                var place = Body.Attach(transform, new Place { Node = node, Position = from.Position, Rotation = from.Rotation, Scale = from.Scale });
                place.Values = part.Values == null ? null : new Dictionary<string, object>(part.Values);
                node.Place = place;
                node.Parts.Add(place);
                map[part.Owner] = transform;
                continue;
            }
            var made = World.Make(node, part.Owner.GetType());
            made.Enabled = part.Enabled;
            made.Flags = part.Flags;
            map[part.Owner] = made.Owner;
            if (part.Values != null)
            {
                made.Values = new Dictionary<string, object>(part.Values);
            }
        }
        foreach (var child in source.Place.Children)
        {
            var copy = Tree(child.Node, map);
            copy.Place.Parent = node.Place;
            node.Place.Children.Add(copy.Place);
            Solids.Count(node.Place, copy.Place.Solids);
        }
        return node;
    }

    private static void CopyFields(Object from, Object to, Dictionary<Object, Object> map)
    {
        var body = (Body)to.__sim;
        if (body.Values != null)
        {
            foreach (string key in new List<string>(body.Values.Keys))
            {
                if (body.Values[key] is Object o && map.TryGetValue(o, out var other)) body.Values[key] = other;
            }
        }
        foreach (var field in Of(from.GetType())) field.SetValue(to, Value(field.GetValue(from), field.FieldType, map, 0));
    }

    public static FieldInfo[] Of(Type type)
    {
        lock (Fields)
        {
            if (Fields.TryGetValue(type, out var found)) return found;
            var list = new List<FieldInfo>();
            var levels = new List<Type>();
            for (var at = type; at != null && at != typeof(object); at = at.BaseType)
            {
                // у самих классов движка полей нет: их состояние лежит в Body
                if (at.Assembly.GetName().Name.EndsWith("Module", StringComparison.Ordinal) && typeof(Object).IsAssignableFrom(at)) break;
                levels.Add(at);
            }
            // в файлах Unity поля базового класса идут первыми
            levels.Reverse();
            foreach (var at in levels)
            {
                foreach (var field in at.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (field.IsInitOnly || field.IsNotSerialized) continue;
                    if (!field.IsPublic && field.GetCustomAttribute<SerializeField>() == null) continue;
                    if (Fits(field.FieldType)) list.Add(field);
                }
            }
            return Fields[type] = list.ToArray();
        }
    }

    private static bool Fits(Type type)
    {
        if (type.IsPrimitive || type.IsEnum || type == typeof(string) || typeof(Object).IsAssignableFrom(type)) return true;
        if (type == typeof(AnimationCurve) || type == typeof(Gradient) || type == typeof(RectOffset)) return true;
        if (type.IsArray) return type.GetArrayRank() == 1 && !type.GetElementType()!.IsArray && Fits(type.GetElementType());
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>)) return Fits(type.GetGenericArguments()[0]);
        if (type.IsAbstract || type.IsInterface || typeof(Delegate).IsAssignableFrom(type)) return false;
        if (type.IsValueType && type.Namespace == "UnityEngine") return true;
        return type.IsSerializable && !type.Namespace?.StartsWith("System", StringComparison.Ordinal) == true;
    }

    private static object Value(object value, Type type, Dictionary<Object, Object> map, int depth)
    {
        switch (value)
        {
            case null when type.IsArray:
                return Array.CreateInstance(type.GetElementType()!, 0);
            case null when type.IsGenericType:
                return Activator.CreateInstance(type);
            case null:
                // пустых ссылок на простые данные Unity не хранит: на их месте появляется чистый объект
                if (type == typeof(string)) return "";
                if (typeof(Object).IsAssignableFrom(type) || type.IsAbstract || depth > 6) return null;
                return type.GetConstructor(Type.EmptyTypes)?.Invoke(null) ?? FormatterServices.GetUninitializedObject(type);
            case Object o:
                return map.TryGetValue(o, out var copy) ? copy : o;
            case Array array:
                var made = Array.CreateInstance(type.GetElementType()!, array.Length);
                for (int i = 0; i < array.Length; i++) made.SetValue(Value(array.GetValue(i), type.GetElementType(), map, depth), i);
                return made;
            case IList list when type.IsGenericType:
                var result = (IList)Activator.CreateInstance(type);
                foreach (object item in list) result.Add(Value(item, type.GetGenericArguments()[0], map, depth));
                return result;
        }
        if (value is string or AnimationCurve or Gradient || type.IsPrimitive || type.IsEnum || type.IsValueType && type.Namespace == "UnityEngine" || depth > 6) return value;
        // несохраняемое в копию не идёт: у неё оно такое, каким его создаёт конструктор
        var maker = value.GetType().GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
        object clone = maker?.Invoke(null) ?? FormatterServices.GetUninitializedObject(value.GetType());
        for (var at = value.GetType(); at != null && at != typeof(object); at = at.BaseType)
        {
            foreach (var field in at.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                bool kept = !field.IsInitOnly && !field.IsNotSerialized && (field.IsPublic || field.GetCustomAttribute<SerializeField>() != null) && Fits(field.FieldType);
                if (kept) field.SetValue(clone, Value(field.GetValue(value), field.FieldType, map, depth + 1));
            }
        }
        return clone;
    }
}

// Заготовки интерфейса из закрытых файлов Unity: вместо них растут пустые объекты с теми частями, которые у них спросят
public static class Wilds
{
    private static readonly Dictionary<(string, Type), Object> Loaded = new();
    private static int _depth;

    public static Object Load(string path, Type type)
    {
        if (Loaded.TryGetValue((path, type), out var found) && Body.Alive(found)) return found;
        var made = Shelves.Load(path, type) ?? Make(type, path.Substring(path.LastIndexOf('/') + 1), null);
        return Loaded[(path, type)] = made;
    }

    public static Type Concrete(Type type)
    {
        if (type == null || type.IsInterface || !typeof(Component).IsAssignableFrom(type)) return null;
        if (!type.IsAbstract) return type == typeof(Component) || type == typeof(Behaviour) || type == typeof(MonoBehaviour) ? null : type;
        return type.Name switch
        {
            "Graphic" or "MaskableGraphic" => type.Assembly.GetType("UnityEngine.UI.Image"),
            "LayoutGroup" or "HorizontalOrVerticalLayoutGroup" => type.Assembly.GetType("UnityEngine.UI.VerticalLayoutGroup"),
            _ => null,
        };
    }

    public static Place Child(Place parent, string name)
    {
        var node = World.NewNode(new GameObjectSeed().Make(), name, parent.Owner.GetType());
        node.Wild = true;
        World.SetParent(node.Place, parent, false);
        return node.Place;
    }

    private static Object Make(Type type, string name, Place under)
    {
        if (type == typeof(GameObject) || typeof(Component).IsAssignableFrom(type))
        {
            var real = type == typeof(GameObject) ? null : Concrete(type);
            if (type != typeof(GameObject) && real == null) return null;
            bool flat = real?.Namespace is { } space && (space.Contains("UI") || space.Contains("TMPro")) || real == typeof(CanvasRenderer) || under?.Owner is RectTransform;
            var node = World.NewNode(new GameObjectSeed().Make(), name, flat ? typeof(RectTransform) : null);
            node.Wild = true;
            if (under == null) node.Template = true;
            else World.SetParent(node.Place, under, false);
            return real == null ? node.Owner : World.Add(node, real).Component;
        }
        if (type == typeof(Texture2D) || type == typeof(Texture)) return new Texture2D(4, 4) { name = name };
        if (type == typeof(Material)) return new Material(Assets.Shader("any")) { name = name };
        if (type == typeof(Mesh)) return new Mesh { name = name };
        if (type == typeof(Sprite)) return Sprite.Create(new Texture2D(4, 4), new Rect(0, 0, 4, 4), Vector2.zero);
        if (type == typeof(TextAsset)) return Texts.Make(name);
        if (type.IsAbstract) return null;
        if (typeof(ScriptableObject).IsAssignableFrom(type))
        {
            var made = ScriptableObject.CreateInstance(type);
            foreach (var field in type.GetFields())
            {
                if (field.FieldType != typeof(Gradient) || field.GetValue(made) != null) continue;
                // прозрачный: цвет земли остаётся своим
                var clear = new Gradient();
                clear.alphaKeys = new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(0f, 1f) };
                field.SetValue(made, clear);
            }
            // кривые из закрытых файлов нужны только свету и дыму
            foreach (var field in type.GetFields()) if (field.FieldType == typeof(AnimationCurve) && field.GetValue(made) == null) field.SetValue(made, AnimationCurve.Linear(0f, 0f, 1f, 1f));
            return made;
        }
        var bare = (Object)FormatterServices.GetUninitializedObject(type);
        Body.Attach(bare, new Body { Name = name });
        return bare;
    }

    // Ссылки, которые в Unity проставлены руками в заготовке
    public static void Fill(Component component)
    {
        if (_depth >= 3) return;
        _depth++;
        try
        {
            foreach (var field in Cloner.Of(component.GetType()))
            {
                object value = field.GetValue(component);
                if (typeof(Object).IsAssignableFrom(field.FieldType) && value is null)
                {
                    // стандартным элементам интерфейса пустые ссылки не мешают
                    if (field.DeclaringType!.Namespace?.StartsWith("UnityEngine", StringComparison.Ordinal) == true && !typeof(Component).IsAssignableFrom(field.FieldType)) continue;
                    field.SetValue(component, Make(field.FieldType, field.Name, Node.Of(component).Place));
                }
                else if (value is null && (field.FieldType.IsArray || field.FieldType.IsGenericType))
                {
                    field.SetValue(component, field.FieldType.IsArray ? Array.CreateInstance(field.FieldType.GetElementType()!, 0) : Activator.CreateInstance(field.FieldType));
                }
            }
        }
        finally
        {
            _depth--;
        }
    }

    private readonly struct GameObjectSeed
    {
        public GameObject Make() => (GameObject)FormatterServices.GetUninitializedObject(typeof(GameObject));
    }
}
