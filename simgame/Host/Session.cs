using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using SimGame.Engine;
using UnityEngine;
using Node = SimGame.Engine.Node;

namespace SimGame;

internal static class Session
{
    // Коды, с которыми партия кончается сама. Любой другой — падение, зависание или вышедший срок: их ждёт stand.py
    private const int Clean = 0, ErrorsLogged = 10, NeverClosed = 11;

    public static int Run(Dictionary<string, string> options)
    {
        string game = Path.GetFullPath(options["game"]);
        string home = Path.GetFullPath(options["home"]);
        Directory.CreateDirectory(home);
        Engine.Game.DataPath = Path.Combine(game, "VoxelTycoon_Data").Replace('\\', '/');
        Engine.Game.PersistentPath = home.Replace('\\', '/');
        Engine.Game.Version = options.TryGetValue("version", out string version) ? version : "0.90.0.1";
        Engine.Game.LogFile = Path.Combine(home, "Player.log");
        Output.Open(Engine.Game.LogFile);
        if (options.ContainsKey("echo")) Output.Line = Console.WriteLine;
        float step = Number(options, "step", 1f / 30f);
        float pace = Number(options, "pace", 0f);
        float limit = Number(options, "limit", 60f);

        if (options.TryGetValue("mods", out string mods)) Surroundings.UseMods(Path.GetFullPath(mods));
        Shifted.Ports = (int)Number(options, "ports", 0f);
        Shifted.Offset = Number(options, "offset", 0f);
        if (options.TryGetValue("origin", out string origin)) Shifted.Origin = DateTime.Parse(origin, null, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        var meeting = options.TryGetValue("clock", out string clock) ? new Meeting(clock, (int)Number(options, "slot", 0f), Number(options, "offset", 0f)) : null;
        UnitySynchronizationContext.InitializeSynchronizationContext();
        Scenes.Builders["MainMenuScene"] = Scenes.Builders["#0"] = () => Open("level0");
        Scenes.Builders["GameScene"] = Scenes.Builders["#1"] = () => Open("level1");
        Scenes.Left = Surroundings.Forget;
        // о пополнении такого списка игра должна сказать (Surroundings.Silence), а это известно только про здания с лентами
        Loop.Altered = method => method.DeclaringType != typeof(VoxelTycoon.Buildings.StorageNetworkBuilding) || HarmonyLib.Harmony.GetPatchInfo(method) != null;
        Scenes.Load("MainMenuScene");

        var watch = Stopwatch.StartNew();
        string scene = "";
        double due = 0, linger = Number(options, "linger", 0f), crop = Number(options, "crop", 0f);
        double paced = 0;
        string state = null;
        double until = Number(options, "until", 0f), offset = Number(options, "offset", 0f);
        Costs.On = options.TryGetValue("costs", out string costs);
        if (options.TryGetValue("time", out string timed)) Surroundings.Timed = timed.Split(',');
        Smaller.Around = (int)Number(options, "around", 0f);
        bool played = false;
        double close = double.PositiveInfinity;
        Watch(Number(options, "stuck", 60f), Number(options, "deadline", 600f));
        while (Clock.Unscaled < limit && !Engine.Game.QuitRequested)
        {
            // все гости ушли и дела хоста кончились (linger) или вышел срок этой стороны (until), всё по общим часам
            if (Clock.Frame % 15 == 0 && (linger > 0 && Clock.Unscaled + offset > linger && meeting?.Alone == true || until > 0 && Clock.Unscaled + offset > until))
            {
                linger = until = 0;
                Finish();
                close = Clock.Unscaled + 10;
            }
            // гость, ушедший в свой мир, по часам мода не закрывается: окно закрывает стенд
            if (Clock.Unscaled > close) Application.Quit();
            Costs.Measure("# wait for others", () =>
            {
                // меню открывается само по себе: ждать остальных нужно, когда начинается игра
                if (Clock.Frame > 0) meeting?.Wait(Clock.Unscaled);
            });
            double began = watch.Elapsed.TotalSeconds;
            Costs.Measure("# frame itself", () => Loop.Frame(step));
            double took = watch.Elapsed.TotalSeconds - began;
            if (took > 1) Console.WriteLine($"[{watch.Elapsed.TotalSeconds:0.0}] frame {Clock.Frame} took {took:0.0} s");
            if (Costs.On && !played && scene == "GameScene" && !Joining() && Clock.Frame % 300 == 0)
            {
                played = true;
                Costs.Report(costs, $"{watch.Elapsed.TotalSeconds:0.0} s, {Clock.Unscaled:0} s of the game, world is loaded");
            }
            // сохранение читается настоящее время, а часы игры тем временем бегут: мира к этому часу может ещё не быть
            if (crop > 0 && Clock.Unscaled > crop && state == "Hosting")
            {
                crop = 0;
                Smaller.Crop();
            }
            if (scene != Scenes.Name)
            {
                if (Costs.On) Costs.Report(costs, $"{watch.Elapsed.TotalSeconds:0.0} s, {Clock.Unscaled:0} s of the game, left {scene}");
                scene = Scenes.Name;
                Console.WriteLine($"[{watch.Elapsed.TotalSeconds:0.0}] scene {scene}");
            }
            // вход в мир держится на настоящей работе с диском и сетью: там часы идут обычным ходом
            if (_state?.Invoke() is { } now && now != state)
            {
                Console.WriteLine($"[{watch.Elapsed.TotalSeconds:0.00}] {state} -> {now}, {Clock.Unscaled + offset:0.00} s of the game, waited {meeting?.Waited:0.00} s in {meeting?.Waits}, paced {paced:0.00} s");
                state = now;
            }
            float speed = pace > 0f ? pace : Joining() ? 1f : 0f;
            if (speed > 0f)
            {
                // долгий кадр не навёрстываем: в игре после заминки время тоже не ускоряется
                due = Math.Max(due + step / speed, watch.Elapsed.TotalSeconds);
                double ahead = due - watch.Elapsed.TotalSeconds;
                if (ahead > 0.001) paced += ahead;
                if (ahead > 0.001) Costs.Measure("# real-time pace", () => Thread.Sleep((int)(ahead * 1000)));
            }
        }
        meeting?.Leave();
        Console.WriteLine($"waited {meeting?.Waited:0.0} s in {meeting?.Waits} waits, paced {paced:0.0} s");
        if (Costs.On) Costs.Report(costs, $"{watch.Elapsed.TotalSeconds:0.0} s, end");
        Console.WriteLine($"{Clock.Frame} frames, {Clock.Unscaled:0.0} s of the game in {watch.Elapsed.TotalSeconds:0.0} s, {Output.Errors} errors, memory tidied {GC.CollectionCount(0)} times");
        if (options.TryGetValue("missing", out string names))
        {
            foreach (var (name, count) in Missing.Report(names).Take(60)) Console.WriteLine($"{count,9} {name}");
        }
        if (!Engine.Game.QuitRequested)
        {
            Console.WriteLine($"limit {limit} s: the game never closed");
            return NeverClosed;
        }
        return Output.Errors == 0 ? Clean : ErrorsLogged;
    }

    // Кадр, который не кончается, — зависание: прерываем его, и в журнал попадает место, где игра застряла
    private static System.Reflection.Assembly _mod;
    private static Func<string> _state;

    private static bool Joining()
    {
        // игра загружает мод заново при каждом построении меню: нужна последняя копия
        if (Clock.Frame % 15 == 0)
        {
            var mod = AppDomain.CurrentDomain.GetAssemblies().LastOrDefault(a => a.GetType("VoxelTycoonMP.Net.SessionController") != null);
            if (mod != null && mod != _mod)
            {
                _mod = mod;
                var state = mod.GetType("VoxelTycoonMP.Net.SessionController").GetProperty("State", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                _state = (Func<string>)typeof(Session).GetMethod(nameof(Named), System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).MakeGenericMethod(state.PropertyType)
                    .Invoke(null, new[] { state.GetGetMethod(true), mod.GetType("VoxelTycoonMP.Net.SessionController").GetField("KeyRoleState", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)?.GetValue(null) });
            }
        }
        return _state?.Invoke() is "Connecting" or "ReceivingCheckpoint" or "LoadingWorld";
    }

    // спрашиваем каждый кадр, а меняется состояние раз десять за партию: имя ищем, только когда оно другое
    private static Func<string> Named<T>(System.Reflection.MethodInfo getter, string slot) where T : struct
    {
        var get = (Func<T>)Delegate.CreateDelegate(typeof(Func<T>), getter);
        var last = get();
        string name = last.ToString();
        object kept = null;
        return () =>
        {
            // слот, где мод держит состояние: пока в нём тот же объект, сменить его никто не мог
            object raw = slot == null ? null : AppDomain.CurrentDomain.GetData(slot);
            if (raw != null && ReferenceEquals(raw, kept)) return name;
            kept = raw;
            var now = get();
            if (EqualityComparer<T>.Default.Equals(now, last)) return name;
            last = now;
            return name = now.ToString();
        };
    }

    // время прогона вышло: закрывает игру сам мод, как и без спешки
    private static void Finish()
    {
        var set = _mod?.GetType("VoxelTycoonMP.Net.SharedState", true).GetMethod("Set", new[] { typeof(string), typeof(object) });
        set?.Invoke(null, new object[] { "VTMP.LiveTest.duration", "1" });
        // гостя, которого не пустили в мир, закрывает меню
        set?.Invoke(null, new object[] { "VTMP.LiveTest.GuestDeadline", 1.0 });
    }

    private static void Watch(float patience, float deadline)
    {
        var game = Thread.CurrentThread;
        new Thread(() =>
        {
            int frame = -1;
            Stopwatch since = Stopwatch.StartNew(), all = Stopwatch.StartNew();
            while (true)
            {
                Thread.Sleep(500);
                if (all.Elapsed.TotalSeconds > deadline)
                {
                    Console.WriteLine($"deadline {deadline} s, frame {Clock.Frame}, {Clock.Unscaled:0.0} s of the game");
                    Process.GetCurrentProcess().Kill();
                }
                if (frame != Clock.Frame)
                {
                    frame = Clock.Frame;
                    since.Restart();
                }
                else if (since.Elapsed.TotalSeconds > patience)
                {
                    Console.WriteLine($"frame {frame} is stuck for {patience} s");
                    game.Abort();
                    since.Restart();
                }
            }
        }) { IsBackground = true }.Start();
    }

    private static void Open(string level)
    {
        Surroundings.Silence();
        Shelves.Scene(level);
    }

    private static float Number(Dictionary<string, string> options, string key, float otherwise) =>
        options.TryGetValue(key, out string text) ? float.Parse(text, CultureInfo.InvariantCulture) : otherwise;
}
