// Локальные переменные мода: опись и переименование по спецификации.
//
//     dotnet run --project tools/local_names -c Release -- inventory <out.tsv>
//     dotnet run --project tools/local_names -c Release -- apply <spec.tsv> [--check]
//     dotnet run --project tools/local_names -c Release -- loops --apply | --check
//
// inventory: по строке на локальную переменную —
//     файл, строка объявления, вид, имя, тип, число обращений, метод, откуда берётся значение.
// apply: строки «файл <TAB> строка объявления <TAB> старое имя <TAB> новое имя».
//     Переименовывается сам символ (объявление и все обращения к нему по семантической модели),
//     поэтому одноимённые поля, свойства и переменные соседних методов не задеваются.
//     Отказ, если новое имя уже встречается в том же члене класса (перекрытие поля или другой
//     переменной сменило бы смысл) или в области видимости уже есть локальная с таким именем.
//     Параметры методов не переименовываются: имена параметров Harmony-патчей связывают патч с
//     методом игры, а именованные аргументы — с вызовами.
// После apply `python tools/il_compare.py compare <снимок>` обязан дать changed=0: у локальных
// переменных в IL нет имён.
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal static class Program
{
	private static string _root;

	private static int Main(string[] args)
	{
		if (args.Length < 2)
		{
			Console.Error.WriteLine("usage: local_names inventory <out.tsv> | apply <spec.tsv> [--check] | loops --apply|--check");
			return 2;
		}
		_root = ModWorkspace.Root;
		CSharpCompilation compilation = ModWorkspace.Load(out Dictionary<SyntaxTree, SourceFile> files);
		if (ModWorkspace.ReportErrors(compilation))
		{
			return 1;
		}
		switch (args[0])
		{
			case "inventory":
				return Inventory(compilation, args[1]);
			case "loops":
				return Loops(compilation, files, args[1] == "--check");
			default:
				return Apply(compilation, files, args[1], args.Contains("--check"));
		}
	}

	// (токен объявления, вид) для всех локальных переменных дерева
	private static IEnumerable<(SyntaxToken Token, string Kind, string Source)> Declarations(SyntaxNode root)
	{
		foreach (SyntaxNode node in root.DescendantNodes())
		{
			switch (node)
			{
				case VariableDeclaratorSyntax declarator when declarator.Parent?.Parent is LocalDeclarationStatementSyntax
					|| declarator.Parent?.Parent is ForStatementSyntax || declarator.Parent?.Parent is UsingStatementSyntax
					|| declarator.Parent?.Parent is FixedStatementSyntax:
					yield return (declarator.Identifier, "local", declarator.Initializer?.Value.ToString());
					break;
				case SingleVariableDesignationSyntax designation:
					yield return (designation.Identifier, designation.Parent is DeclarationPatternSyntax || designation.Parent is RecursivePatternSyntax
						? "pattern"
						: "out", designation.Parent?.Parent?.Parent?.Parent?.ToString());
					break;
				case ForEachStatementSyntax loop:
					yield return (loop.Identifier, "foreach", loop.Expression.ToString());
					break;
				case CatchDeclarationSyntax catchDeclaration when !catchDeclaration.Identifier.IsKind(SyntaxKind.None):
					yield return (catchDeclaration.Identifier, "catch", null);
					break;
			}
		}
	}

	private static string MemberName(SyntaxNode node)
	{
		foreach (SyntaxNode ancestor in node.Ancestors())
		{
			switch (ancestor)
			{
				case MethodDeclarationSyntax method:
					return method.Identifier.Text;
				case ConstructorDeclarationSyntax constructor:
					return constructor.Identifier.Text + ".ctor";
				case PropertyDeclarationSyntax property:
					return property.Identifier.Text;
				case LocalFunctionStatementSyntax:
					continue;
				case MemberDeclarationSyntax:
					return ancestor.Kind().ToString();
			}
		}
		return "?";
	}

	private static SyntaxNode MemberOf(SyntaxNode node)
	{
		return node.Ancestors().First(a => a is MemberDeclarationSyntax && !(a is GlobalStatementSyntax));
	}

	private static string OneLine(string text, int max)
	{
		if (text == null)
		{
			return "";
		}
		text = string.Join(" ", text.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
		return text.Length > max ? text.Substring(0, max) + "…" : text;
	}

	private static int Inventory(CSharpCompilation compilation, string output)
	{
		var lines = new List<string>();
		foreach (SyntaxTree tree in compilation.SyntaxTrees.OrderBy(t => t.FilePath))
		{
			SemanticModel model = compilation.GetSemanticModel(tree);
			SyntaxNode root = tree.GetRoot();
			string relative = Path.GetRelativePath(Path.Combine(_root, "src"), tree.FilePath).Replace('\\', '/');
			// обращения к локальным переменным считаем одним проходом по дереву
			var uses = new Dictionary<ISymbol, int>(SymbolEqualityComparer.Default);
			foreach (IdentifierNameSyntax name in root.DescendantNodes().OfType<IdentifierNameSyntax>())
			{
				ISymbol symbol = model.GetSymbolInfo(name).Symbol;
				if (symbol is ILocalSymbol)
				{
					uses[symbol] = uses.TryGetValue(symbol, out int count) ? count + 1 : 1;
				}
			}
			foreach ((SyntaxToken token, string kind, string source) in Declarations(root))
			{
				if (model.GetDeclaredSymbol(token.Parent) is not ILocalSymbol local)
				{
					continue;
				}
				int line = token.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
				string type = local.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
				uses.TryGetValue(local, out int useCount);
				lines.Add(string.Join("\t", relative, line, kind, token.Text, type, useCount, MemberName(token.Parent), OneLine(source, 110)));
			}
		}
		File.WriteAllLines(output, lines, new UTF8Encoding(false));
		Console.WriteLine($"{lines.Count} locals -> {output}");
		return 0;
	}

	private static int Apply(CSharpCompilation compilation, Dictionary<SyntaxTree, SourceFile> files, string specPath, bool check)
	{
		var spec = new Dictionary<(string File, int Line, string Old), string>();
		foreach (string row in File.ReadAllLines(specPath))
		{
			string[] cells = row.Split('\t');
			if (cells.Length < 4 || row.StartsWith("#"))
			{
				continue;
			}
			spec[(cells[0], int.Parse(cells[1]), cells[2])] = cells[3].Trim();
		}
		int applied = 0;
		int refused = 0;
		var seen = new HashSet<(string, int, string)>();
		foreach (SyntaxTree tree in compilation.SyntaxTrees)
		{
			SourceFile file = files[tree];
			SemanticModel model = compilation.GetSemanticModel(tree);
			SyntaxNode root = tree.GetRoot();
			var renames = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
			// новые имена, уже занятые в члене класса переименованиями этого же прогона
			var takenInMember = new Dictionary<SyntaxNode, List<(ISymbol Symbol, string Name)>>();
			foreach ((SyntaxToken token, _, _) in Declarations(root))
			{
				int line = token.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
				var key = (file.Relative, line, token.Text);
				if (!spec.TryGetValue(key, out string newName) || newName == token.Text)
				{
					continue;
				}
				seen.Add(key);
				ISymbol symbol = model.GetDeclaredSymbol(token.Parent);
				SyntaxNode member = MemberOf(token.Parent);
				string problem = Conflict(model, member, token, symbol, newName, takenInMember);
				if (problem != null)
				{
					Console.WriteLine($"REFUSED {file.Relative}:{line} {token.Text} -> {newName}: {problem}");
					refused++;
					continue;
				}
				renames[symbol] = newName;
				if (!takenInMember.TryGetValue(member, out var taken))
				{
					takenInMember[member] = taken = new List<(ISymbol, string)>();
				}
				taken.Add((symbol, newName));
			}
			if (renames.Count == 0)
			{
				continue;
			}
			applied += renames.Count;
			if (!check)
			{
				WriteRenames(file, model, root, renames);
			}
		}
		foreach (var key in spec.Keys.Where(k => !seen.Contains(k) && spec[k] != k.Old))
		{
			Console.WriteLine($"NOT FOUND {key.File}:{key.Line} {key.Old}");
			refused++;
		}
		Console.WriteLine($"renamed: {applied}, refused: {refused}{(check ? " (check only)" : "")}");
		return 0;
	}

	private static void WriteRenames(SourceFile file, SemanticModel model, SyntaxNode root, Dictionary<ISymbol, string> renames)
	{
		var edits = new List<(int Start, int Length, string Text)>();
		foreach (SyntaxToken token in root.DescendantTokens())
		{
			if (!token.IsKind(SyntaxKind.IdentifierToken))
			{
				continue;
			}
			ISymbol symbol = token.Parent is IdentifierNameSyntax name
				? model.GetSymbolInfo(name).Symbol
				: model.GetDeclaredSymbol(token.Parent);
			if (symbol != null && renames.TryGetValue(symbol, out string newName))
			{
				edits.Add((token.SpanStart, token.Span.Length, newName));
			}
		}
		file.Apply(edits);
	}

	// ── счётчики циклов ──────────────────────────────────────────────────────

	private static readonly string[] LoopLetters = { "i", "j", "k", "l", "m", "n" };

	// Декомпилятор даёт соседним (не вложенным) циклам одного метода разные буквы: i, j, k, l…
	// Каждому счётчику for подбирается первая буква, свободная в его области видимости.
	private static int Loops(CSharpCompilation compilation, Dictionary<SyntaxTree, SourceFile> files, bool check)
	{
		int renamed = 0;
		foreach (SyntaxTree tree in compilation.SyntaxTrees)
		{
			SemanticModel model = compilation.GetSemanticModel(tree);
			SyntaxNode root = tree.GetRoot();
			var declared = Declarations(root).Select(d => (Name: d.Token.Text, Node: d.Token.Parent)).ToList();
			var renames = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
			var takenThisPass = new List<(SyntaxNode Loop, string Name)>();
			foreach (ForStatementSyntax loop in root.DescendantNodes().OfType<ForStatementSyntax>())
			{
				if (loop.Declaration == null || loop.Declaration.Variables.Count != 1)
				{
					continue;
				}
				VariableDeclaratorSyntax counter = loop.Declaration.Variables[0];
				int current = Array.IndexOf(LoopLetters, counter.Identifier.Text);
				if (current <= 0)
				{
					continue;
				}
				for (int candidate = 0; candidate < current; candidate++)
				{
					if (LetterFree(loop, LoopLetters[candidate], declared, takenThisPass))
					{
						renames[model.GetDeclaredSymbol(counter)] = LoopLetters[candidate];
						takenThisPass.Add((loop, LoopLetters[candidate]));
						break;
					}
				}
			}
			renamed += renames.Count;
			if (renames.Count > 0 && !check)
			{
				WriteRenames(files[tree], model, root, renames);
			}
		}
		Console.WriteLine($"loop counters renamed: {renamed}{(check ? " (check only)" : "")}");
		return 0;
	}

	private static SyntaxNode ScopeOf(SyntaxNode declaration)
	{
		return declaration.AncestorsAndSelf().First(a => a is BlockSyntax || a is ForStatementSyntax || a is ForEachStatementSyntax
			|| a is UsingStatementSyntax || a is FixedStatementSyntax || a is CatchClauseSyntax || a is SwitchSectionSyntax
			|| a is AnonymousFunctionExpressionSyntax || a is MemberDeclarationSyntax);
	}

	private static bool LetterFree(ForStatementSyntax loop, string letter,
		List<(string Name, SyntaxNode Node)> declared, List<(SyntaxNode Loop, string Name)> takenThisPass)
	{
		// буква встречается внутри цикла (переменная, поле, что угодно)
		if (loop.DescendantTokens().Any(t => t.IsKind(SyntaxKind.IdentifierToken) && t.Text == letter))
		{
			return false;
		}
		// переменная с этой буквой объявлена в области, которая охватывает цикл
		foreach ((string name, SyntaxNode node) in declared)
		{
			if (name == letter && ScopeOf(node).Span.Contains(loop.Span))
			{
				return false;
			}
		}
		// параметр охватывающего метода, лямбды или локальной функции
		foreach (SyntaxNode ancestor in loop.Ancestors())
		{
			IEnumerable<ParameterSyntax> parameters = ancestor switch
			{
				BaseMethodDeclarationSyntax method => method.ParameterList.Parameters,
				LocalFunctionStatementSyntax local => local.ParameterList.Parameters,
				ParenthesizedLambdaExpressionSyntax lambda => lambda.ParameterList.Parameters,
				SimpleLambdaExpressionSyntax simple => new[] { simple.Parameter },
				// у анонимного метода список параметров может отсутствовать (delegate { … })
				AnonymousMethodExpressionSyntax anonymous => anonymous.ParameterList == null
					? Array.Empty<ParameterSyntax>()
					: (IEnumerable<ParameterSyntax>)anonymous.ParameterList.Parameters,
				_ => Array.Empty<ParameterSyntax>(),
			};
			if (parameters.Any(p => p.Identifier.Text == letter))
			{
				return false;
			}
		}
		// охватывающий цикл уже получил эту букву в этом же проходе
		return !takenThisPass.Any(t => t.Name == letter && t.Loop.Span.Contains(loop.Span));
	}

	private static string Conflict(SemanticModel model, SyntaxNode member, SyntaxToken declaration, ISymbol symbol, string newName,
		Dictionary<SyntaxNode, List<(ISymbol Symbol, string Name)>> takenInMember)
	{
		// контекстные слова, которые в коде мода — обычные имена переменных
		bool plainWord = newName == "field" || newName == "file" || newName == "property" || newName == "record" || newName == "type";
		if (!SyntaxFacts.IsValidIdentifier(newName) || SyntaxFacts.GetKeywordKind(newName) != SyntaxKind.None
			|| (!plainWord && SyntaxFacts.GetContextualKeywordKind(newName) != SyntaxKind.None))
		{
			return "not a usable identifier";
		}
		// имя уже встречается в этом члене класса: локальная, поле, свойство, метод, параметр…
		// Обращение к члену через точку (x.newName) и имя свойства в инициализаторе — не помеха.
		foreach (SyntaxToken token in member.DescendantTokens())
		{
			if (!token.IsKind(SyntaxKind.IdentifierToken) || token.Text != newName)
			{
				continue;
			}
			bool memberAccessName = token.Parent is IdentifierNameSyntax name
				&& (name.Parent is MemberAccessExpressionSyntax access && access.Name == name
					|| name.Parent is MemberBindingExpressionSyntax
					|| name.Parent is NameColonSyntax
					|| name.Parent is AssignmentExpressionSyntax assignment && assignment.Left == name
						&& assignment.Parent is InitializerExpressionSyntax);
			if (!memberAccessName)
			{
				return "name already used in this member";
			}
		}
		// Две переменные с одним старым именем жили в соседних областях видимости одного члена —
		// им можно дать и одно новое имя. С разными старыми именами — нельзя: области могут пересекаться.
		if (takenInMember.TryGetValue(member, out var taken) && taken.Any(t => t.Name == newName && t.Symbol.Name != symbol.Name))
		{
			return "name already taken by another rename in this member";
		}
		return null;
	}
}
