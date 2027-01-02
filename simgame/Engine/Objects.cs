using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace SimGame.Engine;

// Создание, поиск и уничтожение объектов
public static class World
{
    public static readonly List<Node> Roots = new();
    private static readonly List<(Object Object, double At)> Doomed = new();

    public static Part Add(Node node, Type type)
    {
        if (type == null) throw new ArgumentNullException(nameof(type));
        if (typeof(Transform).IsAssignableFrom(type)) return Reshape(node, type);
        if (type.IsAbstract || !typeof(Component).IsAssignableFrom(type)) throw new ArgumentException($"{type} can not be added");
        var messages = Messages.For(type);
        foreach (var need in messages.Requires)
        {
            var real = Wilds.Concrete(need);
            if (real != null && Find(node, need) == null) Add(node, real);
        }
        var part = Make(node, type);
        // движок сам ставит рисовальщика к системе частиц
        if (type == typeof(ParticleSystem) && Find(node, typeof(ParticleSystemRenderer)) == null) Add(node, typeof(ParticleSystemRenderer));
        if (node.Wild) Wilds.Fill(part.Component);
        Wake(part);
        return part;
    }

    // Объект без Awake: его зовут, когда всё содержимое на месте
    public static Part Make(Node node, Type type)
    {
        var component = (Component)FormatterServices.GetUninitializedObject(type);
        var part = Body.Attach(component, new Part { Node = node, Messages = Messages.For(type) });
        node.Parts.Add(part);
        Solids.Add(part);
        Flat.Add(part);
        if (component is Rigidbody) Solids.Movable(part, true);
        Construct(component, type);
        return part;
    }

    private static void Construct(object target, Type type)
    {
        const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        try
        {
            type.GetConstructor(any, null, Type.EmptyTypes, null)?.Invoke(target, null);
        }
        catch (Exception error)
        {
            Output.Exception(error, target as Object);
        }
    }

    private static Part Reshape(Node node, Type type)
    {
        var place = node.Place;
        if (place.Owner.GetType() == type) return place;
        place.Owner.m_CachedPtr = IntPtr.Zero;
        var transform = (Transform)FormatterServices.GetUninitializedObject(type);
        transform.__sim = place;
        transform.m_CachedPtr = (IntPtr)place.Id;
        place.Owner = transform;
        // прямоугольник бывает только у интерфейса
        node.Wild = true;
        Body.Know(place.Id, transform);
        return place;
    }

    public static Node NewNode(GameObject o, string name, Type transform = null)
    {
        var node = Body.Attach(o, new Node { Name = name });
        var t = (Transform)FormatterServices.GetUninitializedObject(transform ?? typeof(Transform));
        node.Place = Body.Attach(t, new Place { Node = node, Name = name });
        node.Parts.Add(node.Place);
        lock (Roots) Roots.Add(node);
        return node;
    }

    public static void Wake(Part part)
    {
        if (part is Place || !part.Node.ActiveInHierarchy || !Body.Alive(part.Component)) return;
        if (!part.Awoken)
        {
            part.Awoken = true;
            Run(part, part.Messages?.Awake);
        }
        if (part.Enabled && !part.Running && Body.Alive(part.Component) && part.Node.ActiveInHierarchy)
        {
            part.Running = true;
            Run(part, part.Messages?.OnEnable);
            if (part.Running && part.Component is MonoBehaviour) Loop.Join(part);
        }
    }

    public static void Sleep(Part part)
    {
        if (!part.Running) return;
        part.Running = false;
        if (part.Listed) Loop.Left();
        Run(part, part.Messages?.OnDisable);
    }

    public static void Run(Part part, Action<object> message)
    {
        if (message == null) return;
        try
        {
            if (Costs.On) Timed(part, () => message(part.Component));
            else message(part.Component);
        }
        catch (Exception error)
        {
            Output.Exception(error, part.Component);
        }
    }

    // отдельно: замыкание внутри Run выделяло бы память на каждый вызов и без замеров
    public static void Timed(Part part, Action message)
    {
        string name = part.Component.GetType().Name;
        Costs.Measure(name == "UpdateBehaviour" ? part.Node.Name : name, message);
    }

    public static void WakeTree(Node node)
    {
        if (!node.ActiveInHierarchy) return;
        bool outer = node.Waking;
        node.Waking = true;
        foreach (var part in node.Parts.ToArray()) Wake(part);
        node.Waking = outer;
        foreach (var child in node.Place.Children.ToArray()) WakeTree(child.Node);
    }

    public static void SleepTree(Node node)
    {
        foreach (var part in node.Parts.ToArray()) Sleep(part);
        foreach (var child in node.Place.Children.ToArray()) SleepTree(child.Node);
    }

    public static void SetActive(Node node, bool active)
    {
        if (node.Active == active) return;
        if (node.Place.Solids != 0) Solids.Stir();
        bool before = node.ActiveInHierarchy;
        if (!active && before)
        {
            node.Active = false;
            SleepTree(node);
            Loop.StopUnder(node);
            return;
        }
        node.Active = active;
        if (active && node.ActiveInHierarchy) WakeTree(node);
    }

    public static Component Find(Node node, Type type)
    {
        foreach (var part in node.Parts)
        {
            if (type.IsInstanceOfType(part.Owner) && Body.Alive(part.Owner)) return part.Component;
        }
        return null;
    }

    public static Component FindOrGrow(Node node, Type type)
    {
        var found = Find(node, type);
        if (found != null || !node.Wild) return found;
        var real = Wilds.Concrete(type);
        return real == null ? null : Add(node, real).Component;
    }

    public static Component FindDown(Node node, Type type, bool inactive)
    {
        if (inactive || node.Visible)
        {
            var found = Find(node, type);
            if (found is not null) return found;
        }
        foreach (var child in node.Place.Children)
        {
            var found = FindDown(child.Node, type, inactive);
            if (found is not null) return found;
        }
        return null;
    }

    public static void Collect(Node node, Type type, bool down, bool inactive, IList result)
    {
        if (!down || inactive || node.Visible)
        {
            foreach (var part in node.Parts)
            {
                if (type.IsInstanceOfType(part.Owner)) result.Add(part.Owner);
            }
        }
        if (!down) return;
        foreach (var child in node.Place.Children) Collect(child.Node, type, true, inactive, result);
    }

    public static void Destroy(Object o, float delay)
    {
        if (!Body.Alive(o)) return;
        lock (Doomed) Doomed.Add((o, Clock.Now + delay));
    }

    public static void Sweep()
    {
        for (int i = 0; i < Doomed.Count; i++)
        {
            var (target, at) = Doomed[i];
            if (at > Clock.Now) continue;
            Doomed.RemoveAt(i--);
            DestroyNow(target);
        }
    }

    public static void DestroyNow(Object o)
    {
        if (!Body.Alive(o)) return;
        switch (o)
        {
            case GameObject go:
                DestroyTree(Node.Of(go));
                break;
            case Transform:
                Output.Write("Error", "a transform can not be destroyed");
                break;
            case Component component:
                var part = (Part)Body.Of(component);
                End(part);
                part.Node.Parts.Remove(part);
                break;
            default:
                if (o is ScriptableObject)
                {
                    var messages = Messages.For(o.GetType());
                    try
                    {
                        messages.OnDisable?.Invoke(o);
                        messages.OnDestroy?.Invoke(o);
                    }
                    catch (Exception error)
                    {
                        Output.Exception(error, o);
                    }
                }
                Body.Detach(o);
                break;
        }
    }

    private static void End(Part part)
    {
        Farewell(part);
        Gone(part);
    }

    private static void Farewell(Part part)
    {
        Sleep(part);
        if (part.Awoken) Run(part, part.Messages?.OnDestroy);
        if (part.Component is MonoBehaviour script) Loop.StopAll(script);
    }

    private static void Gone(Part part)
    {
        Solids.Drop(part);
        Flat.Drop(part);
        if (part.Owner is Rigidbody) Solids.Movable(part, false);
        Body.Detach(part.Owner);
    }

    private static void DestroyTree(Node node)
    {
        if (node.ActiveInHierarchy) SleepTree(node);
        // сначала прощаются все, потом все исчезают: в OnDestroy соседи ещё живы
        Say(node);
        Kill(node);
        Detach(node.Place);
        lock (Roots) Roots.Drop(node);
    }

    private static void Say(Node node)
    {
        foreach (var part in node.Parts.ToArray()) if (part is not Place && Body.Alive(part.Owner)) Farewell(part);
        foreach (var child in node.Place.Children.ToArray()) Say(child.Node);
    }

    private static void Kill(Node node)
    {
        foreach (var part in node.Parts.ToArray()) Gone(part);
        foreach (var child in node.Place.Children.ToArray()) Kill(child.Node);
        Body.Detach(node.Owner);
        // исчезнувший не держит соседей: одной забытой ссылки на кнопку хватало, чтобы в памяти остался весь прежний мир
        node.Parts.Clear();
        node.Place.Children.Clear();
        node.Place.Values = null;
    }

    private static void Detach(Place place)
    {
        place.Parent?.Children.Drop(place);
        Solids.Count(place.Parent, -place.Solids);
        place.Parent = null;
    }

    public static void SetParent(Place place, Place parent, bool keepWorld)
    {
        if (place.Parent == parent) return;
        for (var up = parent; up != null; up = up.Parent)
        {
            if (up == place) throw new InvalidOperationException("a parent can not be placed under its child");
        }
        bool before = place.Node.ActiveInHierarchy;
        place.World(out var position, out var rotation, out var scale);
        if (place.Parent == null) lock (Roots) Roots.Drop(place.Node);
        var old = place.Parent;
        Detach(place);
        place.Parent = parent;
        Solids.Count(parent, place.Solids);
        Solids.Moved(place);
        if (parent == null) lock (Roots) Roots.Add(place.Node);
        else parent.Children.Add(place);
        if (keepWorld)
        {
            place.WorldPosition = position;
            place.SetWorldRotation(rotation);
            if (parent == null) place.Scale = scale;
            else
            {
                parent.World(out _, out _, out var outer);
                place.Scale = Place.Divide(scale, outer);
            }
        }
        bool after = place.Node.ActiveInHierarchy;
        if (!before && after) WakeTree(place.Node);
        else if (before && !after) SleepTree(place.Node);
        foreach (var part in place.Node.Parts.ToArray()) if (part.Running) Run(part, part.Messages?.OnParentChanged);
        if (old != null) foreach (var part in old.Node.Parts.ToArray()) if (part.Running) Run(part, part.Messages?.OnChildrenChanged);
        if (parent != null) foreach (var part in parent.Node.Parts.ToArray()) if (part.Running) Run(part, part.Messages?.OnChildrenChanged);
    }

    public static IEnumerable<Node> Everything()
    {
        Node[] roots;
        lock (Roots) roots = Roots.ToArray();
        var stack = new Stack<Node>(Enumerable.Reverse(roots));
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            yield return node;
            for (int i = node.Place.Children.Count - 1; i >= 0; i--) stack.Push(node.Place.Children[i].Node);
        }
    }

    public static List<Object> FindAll(Type type, bool inactive)
    {
        var result = new List<Object>();
        foreach (var node in Everything())
        {
            if (node.Template || !inactive && !node.ActiveInHierarchy) continue;
            if (type == typeof(GameObject)) result.Add(node.Owner);
            else foreach (var part in node.Parts) if (type.IsInstanceOfType(part.Owner)) result.Add(part.Owner);
        }
        return result;
    }
}

[StandsFor("UnityEngine.Object")]
public static class ObjectStub
{
    public static int GetInstanceID(Object self) => self.m_CachedPtr == IntPtr.Zero ? 0 : self.__sim is Body body ? body.Id : 0;

    public static bool IsNativeObjectAlive(Object o) => o.m_CachedPtr != IntPtr.Zero;

    public static string GetName(Object self) => self is Component c ? Node.Of(c).Name : Body.Of(self).Name;

    public static void SetName(Object self, string name)
    {
        if (self is Component c) Node.Of(c).Name = name;
        else Body.Of(self).Name = name;
    }

    public static string ToString(Object obj) => Body.Alive(obj) ? $"{GetName(obj)} ({obj.GetType().FullName})" : "null";

    public static HideFlags get_hideFlags(Object self) => Body.Of(self).Flags;

    public static void set_hideFlags(Object self, HideFlags value) => Body.Of(self).Flags = value;

    public static void Destroy(Object obj, float t) => World.Destroy(obj, t);

    public static void DestroyImmediate(Object obj, bool allowDestroyingAssets) => World.DestroyNow(obj);

    public static void DontDestroyOnLoad(Object target)
    {
        var node = target is GameObject go ? Node.Of(go) : Node.Of((Component)target);
        while (node.Place.Parent != null) node = node.Place.Parent.Node;
        node.Persistent = true;
    }

    public static Object[] FindObjectsOfType(Type type) => World.FindAll(type, false).ToArray();

    public static Object[] FindObjectsOfType(Type type, bool includeInactive) => World.FindAll(type, includeInactive).ToArray();

    public static Object[] FindObjectsByType(Type type, FindObjectsInactive findObjectsInactive, FindObjectsSortMode sortMode) => World.FindAll(type, findObjectsInactive == FindObjectsInactive.Include).ToArray();

    public static Object FindObjectFromInstanceID(int instanceID)
    {
        return Body.ById(instanceID);
    }

    public static Object Internal_CloneSingle(Object data) => Cloner.Clone(data);

    public static Object Internal_CloneSingleWithScene(Object data, Scene scene) => Cloner.Clone(data);

    public static Object Internal_CloneSingleWithParent(Object data, Transform parent, bool worldPositionStays) =>
        Cloner.Clone(data, place => World.SetParent(place, parent == null ? null : Place.Of(parent), worldPositionStays));

    public static Object Internal_InstantiateSingle(Object data, Vector3 pos, Quaternion rot) => Cloner.Clone(data, place =>
    {
        place.WorldPosition = pos;
        place.SetWorldRotation(rot);
    });

    public static Object Internal_InstantiateSingleWithParent(Object data, Transform parent, Vector3 pos, Quaternion rot) => Cloner.Clone(data, place =>
    {
        World.SetParent(place, parent == null ? null : Place.Of(parent), false);
        place.WorldPosition = pos;
        place.SetWorldRotation(rot);
    });
}

[StandsFor("UnityEngine.GameObject")]
public static class GameObjectStub
{
    public static void Internal_CreateGameObject(GameObject self, string name) => World.NewNode(self, name ?? "New Game Object");

    public static GameObject CreatePrimitive(PrimitiveType type)
    {
        var o = new GameObject(type.ToString(), typeof(MeshFilter), typeof(MeshRenderer));
        o.GetComponent<MeshFilter>().sharedMesh = new Mesh { name = type.ToString() };
        return o;
    }

    public static T GetComponent<T>(GameObject self) => World.FindOrGrow(Node.Of(self), typeof(T)) is T found ? found : default;

    public static Component GetComponent(GameObject self, Type type) => World.FindOrGrow(Node.Of(self), type);

    public static bool TryGetComponent<T>(GameObject self, out T component)
    {
        component = World.Find(Node.Of(self), typeof(T)) is T found ? found : default;
        return component != null;
    }

    public static Component TryGetComponentInternal(GameObject self, Type type) => World.Find(Node.Of(self), type);

    public static Component GetComponentInChildren(GameObject self, Type type, bool includeInactive)
    {
        var node = Node.Of(self);
        return World.FindDown(node, type, includeInactive || node.Template) ?? (node.Wild ? World.FindOrGrow(node, type) : null);
    }

    public static Component GetComponentInParent(GameObject self, Type type, bool includeInactive)
    {
        for (var place = Node.Of(self).Place; place != null; place = place.Parent)
        {
            if (!includeInactive && !place.Node.Visible) continue;
            var found = World.Find(place.Node, type);
            if (found is not null) return found;
        }
        return null;
    }

    public static Array GetComponentsInternal(GameObject self, Type type, bool useSearchTypeAsArrayReturnType, bool recursive, bool includeInactive, bool reverse, object resultList)
    {
        var found = new List<object>();
        if (reverse)
        {
            for (var place = Node.Of(self).Place; place != null; place = place.Parent)
            {
                if (includeInactive || place.Node.ActiveInHierarchy) World.Collect(place.Node, type, false, true, found);
            }
        }
        else
        {
            World.Collect(Node.Of(self), type, recursive, includeInactive || Node.Of(self).Template, found);
        }
        if (resultList is IList list)
        {
            list.Clear();
            foreach (object o in found) list.Add(o);
            return null;
        }
        var array = Array.CreateInstance(useSearchTypeAsArrayReturnType ? type : typeof(Component), found.Count);
        for (int i = 0; i < found.Count; i++) array.SetValue(found[i], i);
        return array;
    }

    public static Component Internal_AddComponentWithType(GameObject self, Type componentType) => World.Add(Node.Of(self), componentType).Component;

    public static Transform get_transform(GameObject self) => Node.Of(self).Place.Transform;

    public static int get_layer(GameObject self) => Node.Of(self).Layer;

    public static void set_layer(GameObject self, int value)
    {
        var node = Node.Of(self);
        if (node.Layer == value) return;
        node.Layer = value;
        // в сетке столкновений тела разложены по слоям
        foreach (var part in node.Parts) if (part.Owner is Collider) Solids.Spoil(part);
    }

    public static void SetActive(GameObject self, bool value) => World.SetActive(Node.Of(self), value);

    public static bool get_activeSelf(GameObject self) => Node.Of(self).Active;

    public static bool get_active(GameObject self) => Node.Of(self).ActiveInHierarchy;

    public static bool get_activeInHierarchy(GameObject self) => Node.Of(self).ActiveInHierarchy;

    public static string get_tag(GameObject self) => Node.Of(self).Tag;

    public static void set_tag(GameObject self, string value) => Node.Of(self).Tag = value;

    public static Scene get_scene(GameObject self)
    {
        var node = Node.Of(self);
        while (node.Place.Parent != null) node = node.Place.Parent.Node;
        return new Scene { m_Handle = node.Template ? 0 : node.Persistent ? Scenes.PersistentHandle : Scenes.Active };
    }

    public static GameObject Find(string name) => World.Everything().FirstOrDefault(n => n.Name == name && n.ActiveInHierarchy)?.Object;

    public static GameObject FindGameObjectWithTag(string tag) => World.Everything().FirstOrDefault(n => n.Tag == tag && n.ActiveInHierarchy)?.Object;
}

[StandsFor("UnityEngine.Component")]
public static class ComponentStub
{
    public static GameObject get_gameObject(Component self) => Node.Of(self).Object;

    public static Transform get_transform(Component self) => Node.Of(self).Place.Transform;

    public static T GetComponent<T>(Component self) => World.FindOrGrow(Node.Of(self), typeof(T)) is T found ? found : default;

    public static Component GetComponent(Component self, Type type) => World.FindOrGrow(Node.Of(self), type);

    public static bool TryGetComponent<T>(Component self, out T component) => GameObjectStub.TryGetComponent(Node.Of(self).Object, out component);

    public static void GetComponentsForListInternal(Component self, Type searchType, object resultList)
    {
        var list = (IList)resultList;
        list.Clear();
        World.Collect(Node.Of(self), searchType, false, true, list);
    }
}

[StandsFor("UnityEngine.Behaviour")]
public static class BehaviourStub
{
    public static bool get_enabled(Behaviour self) => ((Part)Body.Of(self)).Enabled;

    public static void set_enabled(Behaviour self, bool value)
    {
        var part = (Part)Body.Of(self);
        if (part.Enabled == value) return;
        part.Enabled = value;
        if (value) World.Wake(part);
        else World.Sleep(part);
    }

    public static bool get_isActiveAndEnabled(Behaviour self)
    {
        var part = (Part)Body.Of(self);
        return part.Enabled && part.Node.ActiveInHierarchy;
    }
}

[StandsFor("UnityEngine.ScriptableObject")]
public static class ScriptableObjectStub
{
    public static void CreateScriptableObject(ScriptableObject self) => Body.Attach(self, new Body());

    public static ScriptableObject CreateScriptableObjectInstanceFromType(Type type, bool applyDefaultsAndReset)
    {
        var made = (ScriptableObject)Activator.CreateInstance(type, true);
        var messages = Messages.For(type);
        try
        {
            messages.Awake?.Invoke(made);
            messages.OnEnable?.Invoke(made);
        }
        catch (Exception error)
        {
            Output.Exception(error, made);
        }
        return made;
    }
}

[StandsFor("UnityEngine.Bindings.Unmarshal")]
public static class UnmarshalStub
{
    // адрес объекта у нас — его номер
    public static T UnmarshalUnityObject<T>(IntPtr gcHandlePtr) where T : Object
    {
        return Body.ById((int)gcHandlePtr) as T;
    }
}

internal static class Lists
{
    // новые объекты стоят в конце: искать с начала среди тысяч чанков слишком долго
    public static void Drop<T>(this List<T> list, T item)
    {
        int at = list.LastIndexOf(item);
        if (at >= 0) list.RemoveAt(at);
    }
}
