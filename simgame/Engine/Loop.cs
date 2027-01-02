using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SimGame.Engine;

// Один кадр игры в том же порядке, что у Unity: Start, FixedUpdate, Update, корутины, LateUpdate, удаление
public static class Loop
{
    private sealed class Routine
    {
        public Coroutine Handle;
        public MonoBehaviour Owner;
        public readonly Stack<IEnumerator> Steps = new();
        public Func<bool> Ready;
        public bool EndOfFrame;
        public bool AfterFixed;
        public bool Done;
        public bool Busy;
    }

    // кого и чем звать: метод лежит рядом, чтобы не искать его у тысяч построек каждый кадр
    private struct Turn
    {
        public Part Part;
        public Action Act;
        // Update из одного условия «если этот список не пуст» (так у каждого дома в городе, а их семьсот): пока он пуст, звать незачем.
        // Пустые на месте помечены (Empty), чтобы не заглядывать в память к каждому: пометки обновляет Rouse
        public ICollection Quiet;
        public bool Empty;
    }

    private static readonly List<Turn> Fixed = new(), Each = new(), Late = new();
    private static readonly List<Part> Fresh = new();
    private static readonly List<Routine> Routines = new();
    private static readonly ConditionalWeakTable<Coroutine, Routine> ByHandle = new();
    // ждёт ли кто-нибудь шага физики: их по тринадцать на кадр, а таких корутин почти не бывает
    private static bool _sorted = true, _gone, _afterFixed;

    public static Action BeforeFrame;

    // кто-то выключен или уничтожен: списки почистит следующий кадр
    public static void Left() => _gone = true;

    public static void Join(Part part)
    {
        if (!part.Started || part.Messages.Start != null && !part.Started) Fresh.Add(part);
        var (step, each, late) = (part.Messages.EachFixed, part.Messages.Each, part.Messages.EachLate);
        if (each == null && late == null && step == null) return;
        if (part.Listed) return;
        part.Listed = true;
        if (step != null) Fixed.Add(new Turn { Part = part, Act = Of(part, step) });
        if (each != null) _roused = true;
        if (each != null) Each.Add(new Turn { Part = part, Act = Of(part, each), Quiet = Condition(each)?.GetValue(part.Owner) as ICollection });
        if (late != null) Late.Add(new Turn { Part = part, Act = Of(part, late) });
        if (part.Messages.Order != 0) _sorted = false;
    }

    private static Action Of(Part part, System.Reflection.MethodInfo method) => (Action)Delegate.CreateDelegate(typeof(Action), part.Owner, method);

    private static readonly Dictionary<System.Reflection.MethodInfo, System.Reflection.FieldInfo> Conditions = new();

    // правит ли кто-то этот метод на лету
    public static Func<System.Reflection.MethodInfo, bool> Altered = _ => true;

    public static void Forget() => Conditions.Clear();

    // В одном из таких списков прибавилось: пометки пересчитает ближайший же вызов
    private static bool _roused = true;

    public static void Rouse() => _roused = true;

    private static void Mark(List<Turn> list)
    {
        bool told = _roused;
        _roused = false;
        for (int i = 0; i < list.Count; i++)
        {
            var turn = list[i];
            // первый раз зовём всегда, как положено
            if (turn.Quiet == null || turn.Empty == (turn.Part.Started && turn.Quiet.Count == 0)) continue;
            if (!told && turn.Empty) Output.Write("Error", $"{turn.Part.Owner.GetType().Name} is no longer idle, and nobody called Loop.Rouse");
            turn.Empty = !turn.Empty;
            list[i] = turn;
        }
    }

    // Список, от которого зависит весь метод: «if (_список.Count > 0) { … }» и больше ничего, сам список не подменяют. Смотрим на команды
    // метода, а не на его имя: изменится он в новой версии игры — перестанет подходить, и его станут звать каждый кадр
    private static System.Reflection.FieldInfo Condition(System.Reflection.MethodInfo method)
    {
        if (Conditions.TryGetValue(method, out var field)) return field;
        byte[] code = Altered(method) ? null : method.GetMethodBody()?.GetILAsByteArray();
        // ldarg.0, ldfld, callvirt get_Count, ldc.i4.0, ble — и прыжок ровно на последний ret
        if (code is { Length: > 14 } && code[0] == 0x02 && code[1] == 0x7B && code[6] == 0x6F && code[11] == 0x16 && code[code.Length - 1] == 0x2A
            && (code[12] == 0x31 ? 14 + (sbyte)code[13] : code[12] == 0x3E ? 17 + BitConverter.ToInt32(code, 13) : -1) == code.Length - 1)
        {
            var asked = method.Module.ResolveField(BitConverter.ToInt32(code, 2));
            var count = method.Module.ResolveMethod(BitConverter.ToInt32(code, 7));
            if (asked.IsInitOnly && typeof(ICollection).IsAssignableFrom(asked.FieldType) && count.Name == "get_Count" && count.DeclaringType == asked.FieldType) field = asked;
        }
        return Conditions[method] = field;
    }

    private static void StartFresh()
    {
        if (Fresh.Exists(p => p.Messages.Order != 0))
        {
            var ordered = Fresh.OrderBy(p => p.Messages.Order).ToList();
            Fresh.Clear();
            Fresh.AddRange(ordered);
        }
        for (int i = 0; i < Fresh.Count; i++)
        {
            var part = Fresh[i];
            if (part.Started || !part.Running || !Body.Alive(part.Component)) continue;
            part.Started = true;
            World.Run(part, part.Messages.Start);
        }
        Fresh.Clear();
    }

    private static void Tidy(List<Turn> list, bool sort)
    {
        if (_gone) list.RemoveAll(t => !t.Part.Listed);
        if (!sort) return;
        var ordered = list.OrderBy(t => t.Part.Messages.Order).ToList();
        list.Clear();
        list.AddRange(ordered);
    }

    private static void Unlist(List<Turn> list)
    {
        foreach (var turn in list) if (!turn.Part.Running || !Body.Alive(turn.Part.Owner)) turn.Part.Listed = false;
    }

    private static void Call(List<Turn> list)
    {
        int count = list.Count, i = 0;
        // ошибка одного не мешает остальным: записываем и идём дальше со следующего
        while (i < count)
        {
            try
            {
                for (; i < count; i++)
                {
                    if (_roused && list == Each) Mark(list);
                    var turn = list[i];
                    if (turn.Empty) continue;
                    var part = turn.Part;
                    // уничтоженный уже не Running: перед этим его усыпили (World.Farewell)
                    if (!part.Running) continue;
                    if (!part.Started)
                    {
                        part.Started = true;
                        World.Run(part, part.Messages.Start);
                        if (!part.Running) continue;
                    }
                    if (Costs.On) World.Timed(part, turn.Act);
                    else turn.Act();
                }
            }
            catch (Exception error)
            {
                Output.Exception(error, list[i++].Part.Component);
            }
        }
    }

    public static void Frame(float seconds)
    {
        Clock.Step(seconds);
        BeforeFrame?.Invoke();
        Costs.Measure("# Scenes.Advance", Scenes.Advance);
        if (_gone || !_sorted)
        {
            if (_gone)
            {
                Unlist(Fixed);
                Unlist(Each);
                Unlist(Late);
            }
            Tidy(Fixed, !_sorted);
            Tidy(Each, !_sorted);
            Tidy(Late, !_sorted);
            _gone = false;
            _sorted = true;
        }
        StartFresh();
        for (int guard = 0; Clock.Fixed + Clock.FixedDelta <= Clock.Now && guard < 20; guard++)
        {
            Clock.Fixed += Clock.FixedDelta;
            Call(Fixed);
            Costs.Measure("# Solids.Step", Solids.Step);
            if (!_afterFixed) continue;
            _afterFixed = false;
            Resume(r => r.AfterFixed);
            _afterFixed |= Routines.Exists(r => r.AfterFixed);
        }
        if (Clock.Now - Clock.Fixed > 1.0) Clock.Fixed = Clock.Now;
        // сверка: вдруг в новой версии игры список пополняет кто-то ещё
        if (Clock.Frame % 256 == 0) Mark(Each);
        Call(Each);
        Resume(r => !r.EndOfFrame && !r.AfterFixed);
        Costs.Measure("# tasks", UnitySynchronizationContext.ExecuteTasks);
        Call(Late);
        Resume(r => r.EndOfFrame);
        Costs.Measure("# Sweep", World.Sweep);
    }

    public static Coroutine Begin(MonoBehaviour owner, IEnumerator steps)
    {
        if (!Node.Of(owner).ActiveInHierarchy)
        {
            Output.Write("Error", $"Coroutine couldn't be started because the the game object '{Node.Of(owner).Name}' is inactive!");
            return null;
        }
        var handle = (Coroutine)FormatterServices.GetUninitializedObject(typeof(Coroutine));
        GC.SuppressFinalize(handle);
        var routine = new Routine { Handle = handle, Owner = owner };
        routine.Steps.Push(steps);
        ByHandle.Add(handle, routine);
        Routines.Add(routine);
        Advance(routine);
        return handle;
    }

    private static void Resume(Func<Routine, bool> which)
    {
        int count = Routines.Count;
        for (int i = 0; i < count; i++)
        {
            var routine = Routines[i];
            if (routine.Done || routine.Busy || !which(routine)) continue;
            if (!Body.Alive(routine.Owner) || !Node.Of(routine.Owner).ActiveInHierarchy)
            {
                routine.Done = true;
                continue;
            }
            bool ready;
            try
            {
                ready = routine.Ready == null || routine.Ready();
            }
            catch (Exception error)
            {
                Output.Exception(error, routine.Owner);
                routine.Done = true;
                continue;
            }
            if (ready) Advance(routine);
        }
        Routines.RemoveAll(r => r.Done);
    }

    private static bool Move(IEnumerator step)
    {
        bool more = false;
        Costs.Measure("yield " + step.GetType().DeclaringType?.Name + step.GetType().Name, () => more = step.MoveNext());
        return more;
    }

    private static void Advance(Routine routine)
    {
        routine.Ready = null;
        routine.EndOfFrame = false;
        routine.AfterFixed = false;
        routine.Busy = true;
        try
        {
            while (!routine.Done)
            {
                var step = routine.Steps.Peek();
                if (!(Costs.On ? Move(step) : step.MoveNext()))
                {
                    routine.Steps.Pop();
                    if (routine.Steps.Count == 0) routine.Done = true;
                    continue;
                }
                switch (step.Current)
                {
                    case IEnumerator inner:
                        routine.Steps.Push(inner);
                        continue;
                    case WaitForSeconds wait:
                        double until = Clock.Now + wait.m_Seconds;
                        routine.Ready = () => Clock.Now >= until;
                        return;
                    case WaitForEndOfFrame:
                        routine.EndOfFrame = true;
                        return;
                    case WaitForFixedUpdate:
                        routine.AfterFixed = _afterFixed = true;
                        return;
                    case Coroutine other:
                        if (!ByHandle.TryGetValue(other, out var target) || target.Done) return;
                        routine.Ready = () => target.Done;
                        return;
                    case AsyncOperation operation:
                        routine.Ready = () => operation.isDone;
                        return;
                    default:
                        return;
                }
            }
        }
        catch (Exception error)
        {
            routine.Done = true;
            Output.Exception(error, Body.Alive(routine.Owner) ? routine.Owner : null);
        }
        finally
        {
            routine.Busy = false;
        }
    }

    public static void Stop(Coroutine handle)
    {
        if (handle != null && ByHandle.TryGetValue(handle, out var routine)) routine.Done = true;
    }

    public static void Stop(MonoBehaviour owner, IEnumerator steps)
    {
        foreach (var routine in Routines) if (ReferenceEquals(routine.Owner, owner) && routine.Steps.Contains(steps)) routine.Done = true;
    }

    public static void StopAll(MonoBehaviour owner)
    {
        foreach (var routine in Routines) if (ReferenceEquals(routine.Owner, owner)) routine.Done = true;
    }

    public static void StopUnder(Node node)
    {
        foreach (var routine in Routines)
        {
            if (!routine.Done && (!Body.Alive(routine.Owner) || !Node.Of(routine.Owner).ActiveInHierarchy)) routine.Done = true;
        }
    }
}

// Сцены игры пустые: всё, что в них лежало, создаёт переданная функция
public static class Scenes
{
    public const int PersistentHandle = 1;
    public static int Active = 2;
    public static string Name = "";
    public static readonly Dictionary<string, Action> Builders = new();

    // прежняя сцена убрана, новая ещё не построена
    public static Action Left;

    private static (string Name, AsyncOperation Operation)? _next;

    public static AsyncOperation Load(string name)
    {
        var operation = Operations.Create(false);
        _next = (name, operation);
        return operation;
    }

    public static void Advance()
    {
        if (_next is not { } next) return;
        _next = null;
        foreach (var node in World.Roots.Where(n => !n.Persistent && !n.Template).ToArray()) World.DestroyNow(node.Object);
        Left?.Invoke();
        if (Name != "") Body.Unload();
        var old = new Scene { m_Handle = Active };
        Active++;
        Name = next.Name;
        var now = new Scene { m_Handle = Active };
        if (!Builders.TryGetValue(Name, out var build)) throw new InvalidOperationException("unknown scene " + Name);
        build();
        SceneManager.Internal_ActiveSceneChanged(old, now);
        SceneManager.Internal_SceneLoaded(now, LoadSceneMode.Single);
        Operations.Finish(next.Operation);
    }
}

public static class Operations
{
    private sealed class State
    {
        public bool Done;
    }

    private static readonly ConditionalWeakTable<AsyncOperation, State> All = new();

    public static AsyncOperation Create(bool done, Type type = null)
    {
        var operation = (AsyncOperation)FormatterServices.GetUninitializedObject(type ?? typeof(AsyncOperation));
        GC.SuppressFinalize(operation);
        All.Add(operation, new State { Done = done });
        return operation;
    }

    public static bool IsDone(AsyncOperation operation) => !All.TryGetValue(operation, out var state) || state.Done;

    public static void Finish(AsyncOperation operation)
    {
        All.GetOrCreateValue(operation).Done = true;
        operation.InvokeCompletionEvent();
    }
}

[StandsFor("UnityEngine.AsyncOperation")]
public static class AsyncOperationStub
{
    public static bool get_isDone(AsyncOperation self) => Operations.IsDone(self);

    public static float get_progress(AsyncOperation self) => Operations.IsDone(self) ? 1f : 0.5f;
}

[StandsFor("UnityEngine.MonoBehaviour")]
public static class MonoBehaviourStub
{
    public static Coroutine StartCoroutineManaged2(MonoBehaviour self, IEnumerator enumerator) => Loop.Begin(self, enumerator);

    public static Coroutine StartCoroutineManaged(MonoBehaviour self, string methodName, object value)
    {
        const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var method = self.GetType().GetMethod(methodName, any);
        return Loop.Begin(self, (IEnumerator)method.Invoke(self, method.GetParameters().Length == 0 ? null : new[] { value }));
    }

    public static void StopCoroutineManaged(MonoBehaviour self, Coroutine routine) => Loop.Stop(routine);

    public static void StopCoroutineFromEnumeratorManaged(MonoBehaviour self, IEnumerator routine) => Loop.Stop(self, routine);

    public static void StopAllCoroutines(MonoBehaviour self) => Loop.StopAll(self);

    public static bool IsObjectMonoBehaviour(UnityEngine.Object obj) => obj is MonoBehaviour;

    public static void InvokeDelayed(MonoBehaviour self, string methodName, float time, float repeatRate) => Loop.Begin(self, Later(self, methodName, time, repeatRate));

    private static IEnumerator Later(MonoBehaviour self, string methodName, float time, float repeat)
    {
        const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var method = self.GetType().GetMethod(methodName, any, null, Type.EmptyTypes, null);
        yield return new WaitForSeconds(time);
        while (true)
        {
            method.Invoke(self, null);
            if (repeat <= 0f) yield break;
            yield return new WaitForSeconds(repeat);
        }
    }
}

[StandsFor("UnityEngine.SceneManagement.SceneManager")]
public static class SceneManagerStub
{
    public static Scene GetActiveScene() => new() { m_Handle = Scenes.Active };

    public static int get_sceneCount() => 1;

    public static Scene GetSceneAt(int index) => GetActiveScene();
}

[StandsFor("UnityEngine.SceneManagement.SceneManagerAPIInternal")]
public static class SceneLoadStub
{
    public static AsyncOperation LoadSceneAsyncNameIndexInternal(string sceneName, int sceneBuildIndex, LoadSceneParameters parameters, bool mustCompleteNextFrame) => Scenes.Load(sceneName ?? "#" + sceneBuildIndex);
}

[StandsFor("UnityEngine.SceneManagement.Scene")]
public static class SceneStub
{
    public static bool IsValidInternal(int sceneHandle) => sceneHandle != 0;

    public static bool GetIsLoadedInternal(int sceneHandle) => sceneHandle == Scenes.Active || sceneHandle == Scenes.PersistentHandle;

    public static string GetNameInternal(int sceneHandle) => sceneHandle == Scenes.Active ? Scenes.Name : sceneHandle == Scenes.PersistentHandle ? "DontDestroyOnLoad" : "";

    public static int GetRootCountInternal(int sceneHandle) => World.Roots.Count;

    public static void GetRootGameObjectsInternal(int sceneHandle, object resultRootList)
    {
        var list = (IList)resultRootList;
        foreach (var node in World.Roots.Where(n => !n.Template && n.Persistent == (sceneHandle == Scenes.PersistentHandle))) list.Add(node.Object);
    }
}

[StandsFor("UnityEngine.Time")]
public static class TimeStub
{
    public static float get_time() => (float)Clock.Now;
    public static double get_timeAsDouble() => Clock.Now;
    public static float get_timeSinceLevelLoad() => (float)Clock.Now;
    public static float get_deltaTime() => Clock.Delta;
    public static float get_fixedTime() => (float)Clock.Fixed;
    public static float get_unscaledTime() => (float)Clock.Unscaled;
    public static double get_unscaledTimeAsDouble() => Clock.Unscaled;
    public static float get_unscaledDeltaTime() => Clock.UnscaledDelta;
    public static float get_fixedDeltaTime() => Clock.FixedDelta;
    public static void set_fixedDeltaTime(float value) => Clock.FixedDelta = value;
    public static float get_smoothDeltaTime() => Clock.Delta;
    public static float get_timeScale() => Clock.Scale;
    public static void set_timeScale(float value) => Clock.Scale = value;
    public static int get_frameCount() => Clock.Frame;
    public static int get_renderedFrameCount() => Clock.Frame;
    public static float get_realtimeSinceStartup() => (float)Clock.Unscaled;
    public static double get_realtimeSinceStartupAsDouble() => Clock.Unscaled;
}
