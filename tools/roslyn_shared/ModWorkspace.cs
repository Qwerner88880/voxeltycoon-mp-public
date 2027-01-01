// Общая часть Roslyn-инструментов (local_names, modernize): исходники мода как компиляция
// с семантической моделью. Ссылки — те же, что в src/VoxelTycoonMP.csproj.
using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

internal sealed class SourceFile
{
	public string Path;
	public string Relative;
	public bool Bom;
	public string Text;

	public void Write(string text)
	{
		using FileStream stream = File.Create(Path);
		if (Bom)
		{
			stream.Write(new byte[] { 0xEF, 0xBB, 0xBF });
		}
		stream.Write(new UTF8Encoding(false).GetBytes(text));
	}

	// Правки (начало, длина, новый текст) не должны пересекаться.
	public void Apply(IEnumerable<(int Start, int Length, string Text)> edits)
	{
		var text = new StringBuilder(Text);
		foreach ((int start, int length, string replacement) in edits.OrderByDescending(e => e.Start))
		{
			text.Remove(start, length).Insert(start, replacement);
		}
		Write(text.ToString());
	}
}

internal static class ModWorkspace
{
	public static readonly string Root = FindRepoRoot();

	private static string FindRepoRoot()
	{
		string dir = Directory.GetCurrentDirectory();
		while (dir != null && !File.Exists(Path.Combine(dir, "src", "VoxelTycoonMP.csproj")))
		{
			dir = Path.GetDirectoryName(dir);
		}
		return dir ?? throw new InvalidOperationException("run inside the repository");
	}

	public static CSharpCompilation Load(out Dictionary<SyntaxTree, SourceFile> files)
	{
		string src = Path.Combine(Root, "src");
		var references = new List<MetadataReference>();
		string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		string framework = Directory.GetDirectories(
			Path.Combine(userProfile, ".nuget", "packages", "microsoft.netframework.referenceassemblies.net48"))[0];
		framework = Path.Combine(framework, "build", ".NETFramework", "v4.8");
		foreach (string dll in Directory.GetFiles(framework, "*.dll").Concat(Directory.GetFiles(Path.Combine(framework, "Facades"), "*.dll")))
		{
			// System.EnterpriseServices.Wrapper/Thunk — не управляемые сборки
			if (!dll.Contains("EnterpriseServices."))
			{
				references.Add(MetadataReference.CreateFromFile(dll));
			}
		}
		string managed = Path.GetFullPath(Path.Combine(Root, "..", "VoxelTycoon_Data", "Managed"));
		XDocument project = XDocument.Load(Path.Combine(src, "VoxelTycoonMP.csproj"));
		foreach (XElement reference in project.Descendants("Reference"))
		{
			string hint = (string)reference.Attribute("HintPath");
			if (hint != null)
			{
				references.Add(MetadataReference.CreateFromFile(Path.Combine(managed, Path.GetFileName(hint))));
			}
		}
		files = new Dictionary<SyntaxTree, SourceFile>();
		// The Roslyn tools parse the tree with the live-test harness enabled: the production-only
		// LiveTestStub.cs is then excluded and LiveTest stays analyzable/editable. The real build
		// gate still compiles production without VTMP_LIVETEST.
		var options = new CSharpParseOptions(LanguageVersion.CSharp11).WithPreprocessorSymbols("VTMP_LIVETEST");
		foreach (string path in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
		{
			string relative = Path.GetRelativePath(src, path);
			// Compat/089 собирается только для игры 0.89 (GameLine.props), а инструменты разбирают линию 0.90
			if (relative.StartsWith("obj" + Path.DirectorySeparatorChar) || relative.StartsWith("bin" + Path.DirectorySeparatorChar)
				|| relative.StartsWith(Path.Combine("VoxelTycoonMP", "Compat", "089") + Path.DirectorySeparatorChar))
			{
				continue;
			}
			byte[] raw = File.ReadAllBytes(path);
			bool bom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
			string text = new UTF8Encoding(false).GetString(raw, bom ? 3 : 0, raw.Length - (bom ? 3 : 0));
			SyntaxTree tree = CSharpSyntaxTree.ParseText(text, options, path);
			files[tree] = new SourceFile { Path = path, Relative = relative.Replace('\\', '/'), Bom = bom, Text = text };
		}
		return CSharpCompilation.Create("VoxelTycoonMP", files.Keys, references,
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
	}

	// Ошибки компиляции исходников: инструменты не работают по дереву, которое не собирается.
	public static bool ReportErrors(CSharpCompilation compilation)
	{
		var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
		if (errors.Count == 0)
		{
			return false;
		}
		Console.Error.WriteLine($"compilation has {errors.Count} errors:");
		foreach (Diagnostic error in errors.Take(15))
		{
			Console.Error.WriteLine("  " + error);
		}
		return true;
	}
}
