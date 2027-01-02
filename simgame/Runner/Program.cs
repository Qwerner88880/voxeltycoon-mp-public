using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

// Загружает среду Mono из папки игры и запускает в ней SimGame.exe.
//   SimRunner <SimGame.exe> --game <папка игры> --engine <папка библиотек> ...
internal static class Program
{
    private const string Mono = "mono-2.0-bdwgc";

    [DllImport(Mono)] private static extern void mono_set_dirs([MarshalAs(UnmanagedType.LPUTF8Str)] string lib, [MarshalAs(UnmanagedType.LPUTF8Str)] string etc);
    [DllImport(Mono)] private static extern void mono_set_assemblies_path([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Mono)] private static extern void mono_config_parse(IntPtr file);
    [DllImport(Mono)] private static extern void mono_debug_init(int format);
    [DllImport(Mono)] private static extern IntPtr mono_jit_init_version([MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string version);
    [DllImport(Mono)] private static extern IntPtr mono_domain_assembly_open(IntPtr domain, [MarshalAs(UnmanagedType.LPUTF8Str)] string file);
    [DllImport(Mono)] private static extern int mono_jit_exec(IntPtr domain, IntPtr assembly, int count, IntPtr[] arguments);

    [DllImport("kernel32")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32")] private static extern bool SetProcessInformation(IntPtr process, int kind, uint[] throttling, int size);

    private static unsafe int Main(string[] args)
    {
        // программу без окна Windows держит в экономном режиме, на медленных ядрах: вдвое дольше. Отказываемся для своего процесса
        // (4 — ProcessPowerThrottling: версия 1, управляем скоростью исполнения, экономия выключена); приоритет остаётся ниже обычного
        SetProcessInformation(GetCurrentProcess(), 4, new uint[] { 1, 1, 0 }, 12);
        if (args.Length < 1)
        {
            Console.Error.WriteLine("SimRunner <SimGame.exe> --game <folder> --engine <folder> --home <folder> ...");
            return 2;
        }
        string After(string key) => Path.GetFullPath(args[Array.IndexOf(args, key) + 1]);
        string game = After("--game"), engine = After("--engine"), program = Path.GetFullPath(args[0]);
        string mono = Path.Combine(game, "MonoBleedingEdge"), managed = Path.Combine(game, "VoxelTycoon_Data", "Managed");
        NativeLibrary.SetDllImportResolver(Assembly.GetExecutingAssembly(), (name, _, _) => name == Mono ? NativeLibrary.Load(Path.Combine(mono, "EmbedRuntime", Mono + ".dll")) : IntPtr.Zero);
        // без неё в среде игры нет сжатия: мод сжимает сохранение для гостя
        NativeLibrary.Load(Path.Combine(mono, "EmbedRuntime", "MonoPosixHelper.dll"));
        // к каждой сборке из памяти Mono ищет готовый машинный код по всем папкам PATH: там его нет, а поиск занимает полсекунды
        Environment.SetEnvironmentVariable("PATH", "");
        int code = 3;
        // у среды игры свой запас стека больше обычного
        var thread = new Thread(() =>
        {
            mono_set_dirs(File.Exists(Path.Combine(engine, "mscorlib.dll")) ? engine : managed, Path.Combine(mono, "etc"));
            mono_set_assemblies_path(engine + ";" + managed);
            mono_config_parse(IntPtr.Zero);
            mono_debug_init(1);
            if (args.Contains("--garbage")) Sampler.WatchGarbage();
            var table = Unwind.Hide(NativeLibrary.Load(Path.Combine(mono, "EmbedRuntime", Mono + ".dll")));
            var domain = mono_jit_init_version("SimGame", "v4.0.30319");
            Unwind.Restore(table);
            var assembly = mono_domain_assembly_open(domain, program);
            if (assembly == IntPtr.Zero)
            {
                Console.Error.WriteLine("can not open " + program);
                return;
            }
            int sample = Array.IndexOf(args, "--profile");
            if (sample > 0) Sampler.Start();
            var list = new List<IntPtr>(args.Select(Marshal.StringToCoTaskMemUTF8)) { IntPtr.Zero };
            code = mono_jit_exec(domain, assembly, args.Length, list.ToArray());
            if (sample > 0) Sampler.Write(args[sample + 1]);
        }, 64 << 20);
        thread.Start();
        thread.Join();
        Console.Out.Flush();
        // фоновые потоки игры иначе не дадут закрыться
        Environment.Exit(code);
        return code;
    }
}
