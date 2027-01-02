using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace SimGame;

// Настоящая игра без движка и окна. Запускает её Runner в той же среде Mono, что стоит в самой игре:
// так числа с дробной частью считаются одинаково.
//   SimGame.exe --game <папка игры> --engine <папка библиотек> --home <папка настроек и сохранений>
//               [--step 0.0333] [--pace N] [--limit сек] [--mp-livetest ...]
// --pace 0 — так быстро, как успевает компьютер; 1 — со скоростью обычной игры.
internal static class Program
{
    private static int Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var options = new Dictionary<string, string>();
        for (int i = 0; i + 1 < args.Length && args[i].StartsWith("--", StringComparison.Ordinal) && args[i] != "--mp-livetest"; i += 2) options[args[i].Substring(2)] = args[i + 1];
        string[] folders = { Path.GetFullPath(options["engine"]), Path.GetFullPath(Path.Combine(options["game"], "VoxelTycoon_Data", "Managed")) };
        AppDomain.CurrentDomain.AssemblyResolve += (_, wanted) =>
        {
            string name = new AssemblyName(wanted.Name).Name;
            foreach (string folder in folders)
            {
                string file = Path.Combine(folder, name + ".dll");
                if (File.Exists(file)) return Assembly.LoadFrom(file);
            }
            return null;
        };
        return Start(options);
    }

    // отдельно: библиотеки ищутся уже при входе в метод
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Start(Dictionary<string, string> options) => Session.Run(options);
}
