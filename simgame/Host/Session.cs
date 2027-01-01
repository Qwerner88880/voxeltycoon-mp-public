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
        Scenes.Load("MainMenuScene");

        var watch = Stopwatch.StartNew();
        string scene = "";
        double due = 0;
        if (options.TryGetValue("profile", out string profile)) Sampler.Start(profile);
        Watch(Number(options, "stuck", 60f), Number(options, "deadline", 600f));
        while (Clock.Unscaled < limit && !Engine.Game.QuitRequested)
        {
            meeting?.Wait(Clock.Unscaled);
            double began = watch.Elapsed.TotalSeconds;
            Loop.Frame(step);
            double took = watch.Elapsed.TotalSeconds - began;
            if (took > 1) Console.WriteLine($"[{watch.Elapsed.TotalSeconds:0.0}] frame {Clock.Frame} took {took:0.0} s");
            if (scene != Scenes.Name)
            {
                scene = Scenes.Name;
                Console.WriteLine($"[{watch.Elapsed.TotalSeconds:0.0}] scene {scene}");
            }
            // вход в мир держится на настоящей работе с диском и сетью: там часы идут обычным ходом
            float speed = pace > 0f ? pace : Joining() ? 1f : 0f;
            if (speed > 0f)
            {
                // долгий кадр не навёрстываем: в игре после заминки время тоже не ускоряется
                due = Math.Max(due + step / speed, watch.Elapsed.TotalSeconds);
                double ahead = due - watch.Elapsed.TotalSeconds;
                if (ahead > 0.001) Thread.Sleep((int)(ahead * 1000));
            }
        }
        meeting?.Leave();
        Console.WriteLine($"{Clock.Frame} frames, {Clock.Unscaled:0.0} s of the game in {watch.Elapsed.TotalSeconds:0.0} s, {Output.Errors} errors");
        if (options.TryGetValue("missing", out string names))
        {
            foreach (var (name, count) in Missing.Report(names).Take(60)) Console.WriteLine($"{count,9} {name}");
        }
        return Output.Errors == 0 ? 0 : 1;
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
                _state = () => state.GetValue(null).ToString();
            }
        }
        return _state?.Invoke() is "Connecting" or "ReceivingCheckpoint" or "LoadingWorld";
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
