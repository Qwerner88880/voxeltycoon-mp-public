using System;
using System.IO;
using System.Text.Json;

namespace PatchTest;

// Номера версий в обеих README берутся из version.json: шапка уже расходилась с ним.
internal static class ReadmeVersionTests
{
    public static int RunWithoutGame()
    {
        int failed = 0;
        string root = Root();
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "version.json")));
        var old = json.RootElement.GetProperty("lines").GetProperty("0.89");
        foreach (var (file, head, body) in new[]
        {
            ("README.md", "**Протокол:** {0} (игра 0.90), {1} (игра 0.89).", "**{0}** (0.90, протокол {1}) или **{2}** (0.89, протокол {3})"),
            ("README.en.md", "**Protocol:** {0} (game 0.90), {1} (game 0.89).", "**{0}** (0.90, protocol {1}) or **{2}** (0.89, protocol {3})")
        })
        {
            string text = File.ReadAllText(Path.Combine(root, file));
            int protocol = json.RootElement.GetProperty("protocol").GetInt32();
            int oldProtocol = old.GetProperty("protocol").GetInt32();
            foreach (string expected in new[]
            {
                string.Format(head, protocol, oldProtocol),
                string.Format(body, json.RootElement.GetProperty("version").GetString(), protocol, old.GetProperty("version").GetString(), oldProtocol)
            })
            {
                bool ok = text.Contains(expected, StringComparison.Ordinal);
                Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {file}: {expected}");
                if (!ok) failed++;
            }
        }
        return failed;
    }

    private static string Root()
    {
        string directory = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(directory, "version.json")))
        {
            directory = Path.GetDirectoryName(directory) ?? throw new FileNotFoundException("version.json");
        }
        return directory;
    }
}
