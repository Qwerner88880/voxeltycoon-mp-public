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

    private static readonly List<Part> Fixed = new(), Each = new(), Late = new();
    private static readonly List<Part> Fresh = new();
    private static readonly List<Routine> Routines = new();
    private static readonly ConditionalWeakTable<Coroutine, Routine> ByHandle = new();
    private static bool _sorted = true, _gone;

    public static Action BeforeFrame;

    // кто-то выключен или уничтожен: списки почистит следующий кадр
    public static void Left() => _gone = true;

    public static void Join(Part part)
    {
        if (!part.Started || part.Messages.Start != null && !part.Started) Fresh.Add(part);
        if (part.Messages.Update == null && part.Messages.LateUpdate == null && part.Messages.FixedUpdate == null) return;
        if (part.Listed) return;
        part.Listed = true;
        if (part.Messages.FixedUpdate != null) Fixed.Add(part);
        if (part.Messages.Update != null) Each.Add(part);
        if (part.Messages.LateUpdate != null) Late.Add(part);
        if (part.Messages.Order != 0) _sorted = false;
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

    private static void Tidy(List<Part> list, bool sort)
    {
        if (_gone) list.RemoveAll(p => !p.Listed);
        if (!sort) return;
        var ordered = list.OrderBy(p => p.Messages.Order).ToList();
        list.Clear();
        list.AddRange(ordered);
    }

    private static void Unlist(List<Part> list)
    {
        foreach (var part in list) if (!part.Running || !Body.Alive(part.Component)) part.Listed = false;
    }

    private static void Call(List<Part> list, Func<Messages, Action<object>> pick)
    {
        int count = list.Count;
        for (int i = 0; i < count && i < list.Count; i++)
        {
            var part = list[i];
            if (!part.Running || !Body.Alive(part.Component)) continue;
            if (!part.Started)
            {
                part.Started = true;
                World.Run(part, part.Messages.Start);
                if (!part.Running || !Body.Alive(part.Component)) continue;
            }
            World.Run(part, pick(part.Messages));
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
            Call(Fixed, m => m.FixedUpdate);
            Costs.Measure("# Solids.Step", Solids.Step);
            Resume(r => r.AfterFixed);
        }
        if (Clock.Now - Clock.Fixed > 1.0) Clock.Fixed = Clock.Now;
        Call(Each, m => m.Update);
        Resume(r => !r.EndOfFrame && !r.AfterFixed);
        Costs.Measure("# tasks", UnitySynchronizationContext.ExecuteTasks);
        Call(Late, m => m.LateUpdate);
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
                        routine.AfterFixed = true;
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
