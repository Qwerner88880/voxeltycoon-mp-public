using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// Где уходит время (--profile <файл>): раз в 2 мс останавливает поток игры и обходит его стек средствами Windows, не трогая Mono.
// С --garbage — не по времени, а на каждые 64 КБ созданных объектов: видно, кто мусорит и заставляет среду убирать память.
// В файле по строке на стек: «внешний;…;внутренний число». Свод по нему делает stacks.py
internal static unsafe class Sampler
{
    private const string Mono = "mono-2.0-bdwgc";
    private const int Deep = 160, Registers = 1232, Kept = 256 << 10, Rsp = 0x98, Rip = 0xF8;

    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32")] private static extern IntPtr OpenThread(uint access, bool inherit, uint id);
    [DllImport("kernel32")] private static extern uint SuspendThread(IntPtr thread);
    [DllImport("kernel32")] private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32")] private static extern bool GetThreadContext(IntPtr thread, byte* context);
    [DllImport("kernel32")] private static extern IntPtr RtlLookupFunctionEntry(ulong ip, out ulong image, IntPtr history);
    [DllImport("kernel32")] private static extern IntPtr RtlVirtualUnwind(uint type, ulong image, ulong ip, IntPtr entry, byte* context, out IntPtr data, out ulong frame, IntPtr pointers);
    [DllImport("kernel32")] private static extern void GetCurrentThreadStackLimits(out ulong low, out ulong high);
    [DllImport(Mono)] private static extern IntPtr mono_pmip(IntPtr ip);
    [DllImport("dbghelp")] private static extern bool SymInitialize(IntPtr process, string path, bool invade);
    [DllImport("dbghelp")] private static extern bool SymFromAddr(IntPtr process, ulong address, out ulong shift, byte* symbol);

    private static readonly Dictionary<string, int> Stacks = new();
    private static readonly List<ulong[]> Taken = new();
    private static volatile bool _over;
    private static Thread _thread;

    private const int Portion = 64 << 10;
    private static readonly AutoResetEvent Full = new(false), Seen = new(false);
    private static long _made;
    private static uint _game;

    [DllImport(Mono)] private static extern IntPtr mono_profiler_create(IntPtr data);
    [DllImport(Mono)] private static extern int mono_profiler_enable_allocations();
    [DllImport(Mono)] private static extern void mono_profiler_set_gc_allocation_callback(IntPtr profiler, delegate* unmanaged<IntPtr, IntPtr, void> callback);
    [DllImport(Mono)] private static extern uint mono_object_get_size(IntPtr made);

    // до создания домена Mono: потом быстрый путь создания объектов уже мимо нас
    public static void WatchGarbage()
    {
        _game = GetCurrentThreadId();
        mono_profiler_enable_allocations();
        mono_profiler_set_gc_allocation_callback(mono_profiler_create(IntPtr.Zero), &Made);
    }

    [UnmanagedCallersOnly]
    private static void Made(IntPtr profiler, IntPtr made)
    {
        if (_thread == null || _over || GetCurrentThreadId() != _game) return;
        _made += mono_object_get_size(made);
        if (_made < Portion) return;
        _made -= Portion;
        Full.Set();
        Seen.WaitOne();
    }

    // зовёт сам поток игры, до запуска Mono
    public static void Start()
    {
        var game = OpenThread(0x1A, false, GetCurrentThreadId());
        GetCurrentThreadStackLimits(out ulong low, out ulong high);
        _thread = new Thread(() =>
        {
            byte* raw = stackalloc byte[Registers + 16];
            byte* context = (byte*)(((ulong)raw + 15) & ~15ul);
            ulong* stack = stackalloc ulong[Deep];
            byte* copy = (byte*)Marshal.AllocHGlobal(Kept * 4);
            // первый вызов функции Windows ищет её в библиотеке под общим замком: пусть это случится до первой остановки
            foreach (string name in new[] { nameof(SuspendThread), nameof(ResumeThread), nameof(GetThreadContext) })
            {
                Marshal.Prelink(typeof(Sampler).GetMethod(name, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic));
            }
            ResumeThread(IntPtr.Zero);
            GetThreadContext(IntPtr.Zero, context);
            Buffer.MemoryCopy(raw, copy, Kept, 64);
            while (!_over)
            {
                if (_game == 0) Thread.Sleep(2);
                else if (!Full.WaitOne(200)) continue;
                // пока поток стоит, ничего, кроме копирования: он мог уснуть с замком, который нужен обходу стека
                if (SuspendThread(game) == uint.MaxValue) break;
                *(uint*)(context + 0x30) = 0x10000B;
                bool got = GetThreadContext(game, context);
                ulong from = *(ulong*)(context + Rsp), size = 0;
                if (got && from >= low && from < high)
                {
                    size = Math.Min(high - from, Kept);
                    Buffer.MemoryCopy((void*)from, copy, Kept, (long)size);
                }
                ResumeThread(game);
                if (_game != 0) Seen.Set();
                int depth = 0;
                ulong shift = (ulong)copy - from;
                while (size > 0 && depth < Deep)
                {
                    // регистры, что смотрят в стек, переводим на копию
                    for (int at = 0x90; at <= 0xF0; at += 8) if (*(ulong*)(context + at) >= from && *(ulong*)(context + at) < from + size) *(ulong*)(context + at) += shift;
                    ulong ip = *(ulong*)(context + Rip), top = *(ulong*)(context + Rsp);
                    if (ip < 0x10000 || top < (ulong)copy || top >= (ulong)copy + size - 256) break;
                    stack[depth++] = ip;
                    var entry = RtlLookupFunctionEntry(ip, out ulong image, IntPtr.Zero);
                    if (entry == IntPtr.Zero)
                    {
                        *(ulong*)(context + Rip) = *(ulong*)top;
                        *(ulong*)(context + Rsp) = top + 8;
                    }
                    else
                    {
                        // кадр может считаться не от вершины, а от другого регистра: чужое значение в нём увело бы чтение куда попало
                        int based = *(byte*)(image + ((uint*)entry)[2] + 3) & 15;
                        ulong frameAt = based == 0 ? top : *(ulong*)(context + 0x78 + based * 8);
                        if (frameAt < (ulong)copy || frameAt >= (ulong)copy + size) break;
                        RtlVirtualUnwind(0, image, ip, entry, context, out _, out _, IntPtr.Zero);
                    }
                }
                Taken.Add(new ReadOnlySpan<ulong>(stack, depth).ToArray());
            }
        }) { IsBackground = true, Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    // тоже поток игры: имена методов знает только он
    public static void Write(string file)
    {
        _over = true;
        _thread.Join();
        var process = Process.GetCurrentProcess().Handle;
        SymInitialize(process, null, true);
        var modules = Process.GetCurrentProcess().Modules.Cast<ProcessModule>().ToArray();
        var names = new Dictionary<ulong, string>();
        string Name(ulong ip)
        {
            if (names.TryGetValue(ip, out string name)) return name;
            var module = modules.FirstOrDefault(m => ip >= (ulong)m.BaseAddress && ip < (ulong)m.BaseAddress + (ulong)m.ModuleMemorySize);
            if (module != null)
            {
                byte* symbol = stackalloc byte[88 + 512];
                new Span<byte>(symbol, 600).Clear();
                *(uint*)symbol = 88;
                *(uint*)(symbol + 80) = 512;
                name = module.ModuleName + "!" + (SymFromAddr(process, ip, out _, symbol) ? Marshal.PtrToStringAnsi((IntPtr)(symbol + 84)) : "?");
            }
            else
            {
                name = Marshal.PtrToStringUTF8(mono_pmip((IntPtr)ip))?.Trim() ?? "?";
                int end = name.IndexOf(" + 0x", StringComparison.Ordinal);
                if (end > 0) name = name.Substring(0, end);
            }
            return names[ip] = name.Replace(';', ',');
        }
        foreach (var stack in Taken)
        {
            var line = new StringBuilder();
            for (int i = stack.Length - 1; i >= 0; i--) line.Append(line.Length > 0 ? ";" : "").Append(Name(stack[i]));
            string key = line.ToString();
            Stacks[key] = Stacks.GetValueOrDefault(key) + 1;
        }
        File.WriteAllLines(file, Stacks.OrderByDescending(s => s.Value).Select(s => s.Key + " " + s.Value));
        foreach (ProcessThread thread in Process.GetCurrentProcess().Threads)
        {
            if (thread.TotalProcessorTime.TotalSeconds > 0.2) Console.WriteLine($"thread {thread.Id}: {thread.TotalProcessorTime.TotalSeconds:0.0} s");
        }
    }
}
