// Разнесение большого класса по partial-файлам без смены кода: члены класса переносятся
// целиком, вместе со своими комментариями.
//
// План — текстовый файл:
//     src VoxelTycoonMP/TrackSync.cs          исходный файл (от папки src)
//     dir VoxelTycoonMP/TrackSync             куда класть части (исходный файл переезжает туда же)
//     file TrackSync.Bridges.cs               дальше — имена членов, которые уходят в этот файл
//     BuildBridges InstantiateBridge InstantiateTunnel
//     file TrackSync.Repair.cs
//     RepairDepotJunctions Find*              звёздочка в конце — «все, что начинается с»
// Всё, что не названо, остаётся в основном файле (<Класс>.cs). Главным считается первый тип
// файла; остальные типы верхнего уровня остаются в основном файле.
// Каждая часть получает все using исходника — лишние потом снимает dotnet format (IDE0005).
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal static class Splitter
{
	private static SyntaxNode ParseFile(string path, out string text, out bool bom)
	{
		byte[] raw = File.ReadAllBytes(path);
		bom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
		text = new UTF8Encoding(false).GetString(raw, bom ? 3 : 0, raw.Length - (bom ? 3 : 0));
		return CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.CSharp11)).GetRoot();
	}

	private static IEnumerable<string> NamesOf(MemberDeclarationSyntax member)
	{
		switch (member)
		{
			case MethodDeclarationSyntax method:
				yield return method.Identifier.Text;
				break;
			case PropertyDeclarationSyntax property:
				yield return property.Identifier.Text;
				break;
			case BaseTypeDeclarationSyntax type:
				yield return type.Identifier.Text;
				break;
			case DelegateDeclarationSyntax @delegate:
				yield return @delegate.Identifier.Text;
				break;
			case ConstructorDeclarationSyntax:
				yield return ".ctor";
				break;
			case BaseFieldDeclarationSyntax field:
				foreach (VariableDeclaratorSyntax variable in field.Declaration.Variables)
				{
					yield return variable.Identifier.Text;
				}
				break;
			default:
				yield return member.Kind().ToString();
				break;
		}
	}

	// Главный тип файла: первый тип верхнего уровня либо названный в плане (в том числе вложенный).
	private static TypeDeclarationSyntax MainType(SyntaxNode root, string typeName = null)
	{
		return typeName != null
			? root.DescendantNodes().OfType<TypeDeclarationSyntax>().First(t => t.Identifier.Text == typeName)
			: root.DescendantNodes().OfType<TypeDeclarationSyntax>().First(t => t.Parent is BaseNamespaceDeclarationSyntax
				|| t.Parent is CompilationUnitSyntax);
	}

	private static string PartialDeclaration(TypeDeclarationSyntax type)
	{
		return string.Join(" ", type.Modifiers.Select(m => m.Text).Where(m => m != "partial"))
			+ " partial " + type.Keyword.Text + " " + type.Identifier.Text + type.TypeParameterList;
	}

	public static int ListMembers(string relativePath, string typeName = null)
	{
		SyntaxNode root = ParseFile(Path.Combine(ModWorkspace.Root, "src", relativePath), out _, out _);
		TypeDeclarationSyntax type = MainType(root, typeName);
		int index = 0;
		foreach (MemberDeclarationSyntax member in type.Members)
		{
			FileLinePositionSpan span = member.GetLocation().GetLineSpan();
			int lines = span.EndLinePosition.Line - span.StartLinePosition.Line + 1;
			string kind = member is BaseFieldDeclarationSyntax ? "f" : member is BaseTypeDeclarationSyntax ? "T" : "m";
			Console.WriteLine($"{index++,3} {lines,4} {kind} {string.Join(",", NamesOf(member))}");
		}
		return 0;
	}

	public static int Split(string planPath)
	{
		string source = null;
		string directory = null;
		string typeName = null;
		var files = new List<(string Name, List<string> Patterns)>();
		foreach (string rawLine in File.ReadAllLines(planPath))
		{
			string line = rawLine.Trim();
			if (line.Length == 0 || line.StartsWith("#"))
			{
				continue;
			}
			string[] words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
			if (words[0] == "src")
			{
				source = words[1];
			}
			else if (words[0] == "dir")
			{
				directory = words[1];
			}
			else if (words[0] == "type")
			{
				typeName = words[1];
			}
			else if (words[0] == "file")
			{
				files.Add((words[1], new List<string>()));
			}
			else
			{
				files[files.Count - 1].Patterns.AddRange(words);
			}
		}
		string sourcePath = Path.Combine(ModWorkspace.Root, "src", source);
		SyntaxNode root = ParseFile(sourcePath, out string text, out bool bom);
		TypeDeclarationSyntax type = MainType(root, typeName);
		string eol = text.Contains((char)13) ? "" + (char)13 + (char)10 : "" + (char)10;

		// какому файлу принадлежит каждый член (-1 = основной)
		var owner = new List<int>();
		var used = new HashSet<string>();
		foreach (MemberDeclarationSyntax member in type.Members)
		{
			int target = -1;
			foreach (string name in NamesOf(member))
			{
				for (int f = 0; f < files.Count && target < 0; f++)
				{
					foreach (string pattern in files[f].Patterns)
					{
						bool match = pattern.EndsWith("*") ? name.StartsWith(pattern.Substring(0, pattern.Length - 1)) : name == pattern;
						if (match)
						{
							target = f;
							used.Add(pattern);
							break;
						}
					}
				}
			}
			owner.Add(target);
		}
		List<string> unused = files.SelectMany(f => f.Patterns).Where(p => !used.Contains(p)).ToList();
		if (unused.Count > 0)
		{
			Console.Error.WriteLine($"{source}: нет членов с именами: {string.Join(" ", unused)}");
			return 1;
		}

		// шапка части: всё до объявления внешнего типа (using, namespace), затем объявления типов с partial
		TypeDeclarationSyntax outer = type.Parent as TypeDeclarationSyntax;
		if (outer != null && (outer.Parent is TypeDeclarationSyntax || !outer.Modifiers.Any(SyntaxKind.PartialKeyword)))
		{
			Console.Error.WriteLine($"{source}: вложенный тип можно разносить только из partial-класса верхнего уровня");
			return 1;
		}
		string header = text.Substring(0, (outer ?? type).FullSpan.Start);
		string declaration = text.Substring(type.SpanStart, type.OpenBraceToken.Span.End - type.SpanStart);
		if (!type.Modifiers.Any(SyntaxKind.PartialKeyword))
		{
			int keyword = type.Keyword.SpanStart - type.SpanStart;
			declaration = declaration.Substring(0, keyword) + "partial " + declaration.Substring(keyword);
		}
		// у частей — только сам тип: без списка базовых типов и атрибутов
		string partOpen = outer == null
			? PartialDeclaration(type) + eol + "{" + eol
			: PartialDeclaration(outer) + eol + "{" + eol + "	" + PartialDeclaration(type) + eol + "	{" + eol;
		string partClose = outer == null ? "}" + eol : "	}" + eol + "}" + eol;

		Directory.CreateDirectory(Path.Combine(ModWorkspace.Root, "src", directory));
		var encoding = new UTF8Encoding(bom);
		for (int f = 0; f < files.Count; f++)
		{
			var body = new StringBuilder();
			for (int m = 0; m < type.Members.Count; m++)
			{
				if (owner[m] == f)
				{
					body.Append(type.Members[m].ToFullString());
				}
			}
			string part = header + partOpen + body.ToString().TrimStart((char)13, (char)10) + partClose;
			File.WriteAllText(Path.Combine(ModWorkspace.Root, "src", directory, files[f].Name), part, encoding);
		}
		// основной файл: исходник без ушедших членов
		var core = new StringBuilder();
		core.Append(text, 0, type.SpanStart).Append(declaration);
		core.Append(text, type.OpenBraceToken.Span.End, type.OpenBraceToken.FullSpan.End - type.OpenBraceToken.Span.End);
		var kept = new StringBuilder();
		for (int m = 0; m < type.Members.Count; m++)
		{
			if (owner[m] < 0)
			{
				kept.Append(type.Members[m].ToFullString());
			}
		}
		core.Append(kept.ToString().TrimStart((char)13, (char)10));
		core.Append(text, type.CloseBraceToken.FullSpan.Start, text.Length - type.CloseBraceToken.FullSpan.Start);
		string corePath = Path.Combine(ModWorkspace.Root, "src", directory, Path.GetFileName(source));
		File.Delete(sourcePath);
		File.WriteAllText(corePath, core.ToString(), encoding);
		Console.WriteLine($"{source}: {type.Members.Count} членов -> {files.Count + 1} файлов в {directory}");
		return 0;
	}
}
