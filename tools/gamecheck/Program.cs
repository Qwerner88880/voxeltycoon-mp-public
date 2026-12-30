using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mono.Cecil;

const string Usage = """
gamecheck <мод.dll> <старая Managed> <новая Managed> [--json]
gamecheck <мод.dll> --baseline <снимок> <новая Managed> [--json]
gamecheck <мод.dll> [ещё.dll …] --save-baseline <снимок> <Managed>
gamecheck --self-test
Код выхода: 0 — сломанного нет, 1 — есть «СЛОМАНО», 2 — проверка не выполнена.
""";

Console.OutputEncoding = Encoding.UTF8;
try
{
	var rest = args.ToList();
	bool Flag(string name) => rest.Remove(name);
	string Option(string name)
	{
		var at = rest.IndexOf(name);
		if (at < 0 || at + 1 >= rest.Count)
		{
			return null;
		}
		var value = rest[at + 1];
		rest.RemoveRange(at, 2);
		return value;
	}
	if (Flag("--self-test"))
	{
		return SelfTest.Run();
	}
	var json = Flag("--json");
	var save = Option("--save-baseline");
	var baseline = Option("--baseline");
	var mods = rest.Where(a => a.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).ToList();
	// старая и новая папка могут совпадать: Except убрал бы вторую
	var folders = rest.Where(a => !mods.Contains(a)).ToList();
	if (mods.Count == 0 || folders.Count != (save != null || baseline != null ? 1 : 2))
	{
		Console.Error.WriteLine(Usage);
		return 2;
	}

	var now = GameAssemblies.Load(folders[^1]);
	var old = folders.Count == 2 ? GameAssemblies.Load(folders[0]) : null;
	var saved = baseline != null ? Snapshot.Load(baseline) : null;
	var assemblies = now.Assemblies.Union(old?.Assemblies ?? saved?.Assemblies ?? new HashSet<string>()).ToHashSet();
	// перечисления в атрибутах Harmony Cecil читает только найдя их библиотеку
	var resolver = new DefaultAssemblyResolver();
	resolver.AddSearchDirectory(folders[^1]);
	var scans = mods.Select(m => ModScan.Run(ModuleDefinition.ReadModule(m, new ReaderParameters { AssemblyResolver = resolver }), assemblies)).ToList();
	var deps = scans.SelectMany(s => s.Deps.Values).ToList();
	var notes = new SortedSet<string>(scans.SelectMany(s => s.Unresolved), StringComparer.Ordinal);
	// обёртка мода вокруг сборки не видит IL самого мода и дала бы «всё в порядке»
	if (!deps.Any(d => d.Patched))
	{
		Console.Error.WriteLine("В " + string.Join(", ", mods) + " не найдено ни одного патча Harmony: это не DLL мода (загрузчик выпуска не подходит).");
		return 2;
	}
	var types = Compare.Types(deps, old, now);

	if (save != null)
	{
		var snapshot = now.Take(types);
		snapshot.Save(save);
		Console.WriteLine($"Снимок записан: {save} (типов {snapshot.Types.Count}, методов {snapshot.Types.Values.Sum(t => t.Methods.Count)})");
		return 0;
	}

	var current = now.Take(saved != null ? types.Union(saved.Types.Keys) : types);
	var findings = Compare.Run(deps, saved ?? old.Take(types), current, notes);
	var broken = findings.Count(f => f.Level == Level.Broken);
	var patched = deps.Count(d => d.Patched);

	if (json)
	{
		Console.WriteLine(JsonSerializer.Serialize(new { dependencies = deps.Count, patchTargets = patched, findings, unresolved = notes },
			new JsonSerializerOptions
			{
				WriteIndented = true, IncludeFields = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
				PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
			}));
		return broken > 0 ? 1 : 0;
	}

	Console.WriteLine($"Зависимостей мода: {deps.Count}, из них целей патчей: {patched}.");
	foreach (var (level, title) in new[] { (Level.Broken, "СЛОМАНО"), (Level.Check, "ПРОВЕРИТЬ"), (Level.Know, "ЗНАТЬ") })
	{
		var list = findings.Where(f => f.Level == level).ToList();
		Console.WriteLine($"\n=== {title}: {list.Count} ===");
		foreach (var finding in list)
		{
			Console.WriteLine($"{finding.Member}\n  {finding.What}\n  мод: {string.Join(", ", finding.Users)}");
			if (finding.CallsAdded.Length > 0)
			{
				Console.WriteLine("  + вызывает: " + string.Join(", ", finding.CallsAdded));
			}
			if (finding.CallsRemoved.Length > 0)
			{
				Console.WriteLine("  − больше не вызывает: " + string.Join(", ", finding.CallsRemoved));
			}
		}
	}
	Console.WriteLine($"\n=== не разобрано: {notes.Count} ===");
	foreach (var note in notes)
	{
		Console.WriteLine(note);
	}
	Console.WriteLine($"\nИтого: сломано {broken}, проверить {findings.Count(f => f.Level == Level.Check)}, знать {findings.Count(f => f.Level == Level.Know)}.");
	return broken > 0 ? 1 : 0;
}
catch (Exception ex)
{
	Console.Error.WriteLine("Проверка не выполнена: " + ex);
	return 2;
}
