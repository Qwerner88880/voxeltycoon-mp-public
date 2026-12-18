// Опись того, что осталось улучшить в коде мода: размеры и сложность методов, неиспользуемые
// члены, члены, которые можно закрыть, поля для readonly, отражение (в том числе в собственный код),
// числовые коды вместо имён, декомпиляторские обороты, перехват исключений, история в комментариях.
//
//     dotnet run --project tools/modernize -c Release -- audit <отчёт.txt>
//
// Отчёт — список находок по разделам с числами в заголовках; числа удобно сравнивать между
// прогонами (они должны уменьшаться). Ссылки на члены считаются по семантической модели по коду
// мода и patchtest; члены, чьё имя встречается в строковом литерале (отражение, Harmony), не
// считаются неиспользуемыми.
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal static class Audit
{
	private static readonly HashSet<string> HarmonyMethodNames = new()
	{
		"Prefix", "Postfix", "Finalizer", "Transpiler", "Prepare", "Cleanup", "TargetMethod", "TargetMethods"
	};

	private static readonly HashSet<string> UnityMessages = new()
	{
		"Awake", "Start", "Update", "LateUpdate", "FixedUpdate", "OnGUI", "OnDestroy", "OnEnable", "OnDisable",
		"OnApplicationQuit", "OnApplicationFocus", "OnApplicationPause", "OnValidate", "Reset", "OnRectTransformDimensionsChange",
		"OnPointerEnter", "OnPointerExit", "OnPointerClick", "OnPointerDown", "OnPointerUp", "OnBeginDrag", "OnDrag", "OnEndDrag",
		"OnScroll"
	};

	private sealed class Report
	{
		private readonly Dictionary<string, List<string>> _sections = new();
		private readonly List<string> _order = new();

		public void Add(string section, string line)
		{
			if (!_sections.TryGetValue(section, out var lines))
			{
				_sections[section] = lines = new List<string>();
				_order.Add(section);
			}
			lines.Add(line);
		}

		public string Render()
		{
			var sb = new StringBuilder();
			foreach (string section in _order)
			{
				sb.AppendLine($"## {section} — {_sections[section].Count}");
				foreach (string line in _sections[section])
				{
					sb.AppendLine("  " + line);
				}
				sb.AppendLine();
			}
			return sb.ToString();
		}
	}

	private static string Where(SyntaxNode node)
	{
		FileLinePositionSpan span = node.GetLocation().GetLineSpan();
		string path = span.Path.Replace('\\', '/');
		int src = path.IndexOf("/src/", StringComparison.Ordinal);
		int test = path.IndexOf("/patchtest/", StringComparison.Ordinal);
		path = src >= 0 ? path.Substring(src + 5) : test >= 0 ? path.Substring(test + 1) : path;
		return $"{path}:{span.StartLinePosition.Line + 1}";
	}

	private static int Lines(SyntaxNode node)
	{
		FileLinePositionSpan span = node.GetLocation().GetLineSpan();
		return span.EndLinePosition.Line - span.StartLinePosition.Line + 1;
	}

	private static string NameOf(SyntaxNode member)
	{
		return member switch
		{
			MethodDeclarationSyntax m => m.Identifier.Text,
			ConstructorDeclarationSyntax c => c.Identifier.Text + ".ctor",
			AccessorDeclarationSyntax a => (a.Parent?.Parent as PropertyDeclarationSyntax)?.Identifier.Text + "." + a.Keyword.Text,
			LocalFunctionStatementSyntax l => l.Identifier.Text + " (локальная)",
			_ => member.Kind().ToString(),
		};
	}

	private static string TypeNameOf(SyntaxNode node)
	{
		return node.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.Text ?? "?";
	}

	public static int Run(string outputPath)
	{
		CSharpCompilation compilation = ModWorkspace.Load(out Dictionary<SyntaxTree, SourceFile> files);
		if (ModWorkspace.ReportErrors(compilation))
		{
			return 1;
		}
		CSharpCompilation tests = LoadTests(compilation);
		var report = new Report();
		var literals = new HashSet<string>(StringComparer.Ordinal);
		foreach (SyntaxTree tree in compilation.SyntaxTrees.Concat(tests.SyntaxTrees))
		{
			foreach (SyntaxToken token in tree.GetRoot().DescendantTokens().Where(t => t.IsKind(SyntaxKind.StringLiteralToken)))
			{
				foreach (Match word in Regex.Matches(token.ValueText, @"[A-Za-z_][A-Za-z0-9_]*"))
				{
					literals.Add(word.Value);
				}
			}
		}
		var references = CountReferences(compilation, tests, out var outsideType, out var writes);
		foreach (SyntaxTree tree in compilation.SyntaxTrees.OrderBy(t => t.FilePath, StringComparer.Ordinal))
		{
			SemanticModel model = compilation.GetSemanticModel(tree);
			SyntaxNode root = tree.GetRoot();
			MethodMetrics(root, report);
			MembersUsage(model, root, report, references, outsideType, writes, literals);
			Idioms(model, root, report);
			Reflection(model, root, report);
			Exceptions(root, report);
			Comments(root, report);
		}
		InlinedConstants(compilation, references, report);
		Duplicates(compilation, report);
		File.WriteAllText(outputPath, report.Render(), new UTF8Encoding(false));
		Console.WriteLine($"audit -> {outputPath}");
		return 0;
	}

	private static CSharpCompilation LoadTests(CSharpCompilation mod)
	{
		var trees = new List<SyntaxTree>();
		string dir = Path.Combine(ModWorkspace.Root, "patchtest");
		foreach (string path in Directory.GetFiles(dir, "*.cs", SearchOption.AllDirectories))
		{
			string relative = Path.GetRelativePath(dir, path);
			if (relative.StartsWith("obj" + Path.DirectorySeparatorChar) || relative.StartsWith("bin" + Path.DirectorySeparatorChar))
			{
				continue; // сгенерированные файлы сборки — не исходники тестов
			}
			trees.Add(CSharpSyntaxTree.ParseText(File.ReadAllText(path), new CSharpParseOptions(LanguageVersion.Latest), path));
		}
		// ошибки компиляции тестов (net8-API против net48-сборок) не мешают: ссылки на код мода разрешаются
		return CSharpCompilation.Create("PatchTest", trees, mod.References.Append(mod.ToMetadataReference()),
			new CSharpCompilationOptions(OutputKind.ConsoleApplication, allowUnsafe: true));
	}

	// Сколько раз на символ ссылаются (код мода + patchtest), сколько из них — вне его типа,
	// и сколько раз в него пишут вне конструктора/инициализатора.
	private static Dictionary<ISymbol, int> CountReferences(CSharpCompilation mod, CSharpCompilation tests,
		out Dictionary<ISymbol, int> outsideType, out Dictionary<ISymbol, int> writes)
	{
		var counts = new Dictionary<ISymbol, int>(SymbolEqualityComparer.Default);
		outsideType = new Dictionary<ISymbol, int>(SymbolEqualityComparer.Default);
		writes = new Dictionary<ISymbol, int>(SymbolEqualityComparer.Default);
		foreach ((CSharpCompilation compilation, bool isTest) in new[] { (mod, false), (tests, true) })
		{
			foreach (SyntaxTree tree in compilation.SyntaxTrees)
			{
				SemanticModel model = compilation.GetSemanticModel(tree);
				foreach (SimpleNameSyntax name in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
				{
					SymbolInfo info = model.GetSymbolInfo(name);
					ISymbol symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
					if (symbol == null)
					{
						continue;
					}
					symbol = symbol.OriginalDefinition;
					if (symbol is IMethodSymbol { ReducedFrom: not null } reduced)
					{
						symbol = reduced.ReducedFrom.OriginalDefinition;
					}
					if (isTest)
					{
						symbol = MapToMod(symbol, mod);
						if (symbol == null)
						{
							continue;
						}
					}
					counts[symbol] = counts.TryGetValue(symbol, out int c) ? c + 1 : 1;
					INamedTypeSymbol usedIn = model.GetEnclosingSymbol(name.SpanStart)?.ContainingType;
					bool outside = isTest || usedIn == null
						|| !SymbolEqualityComparer.Default.Equals(OutermostType(usedIn), OutermostType(symbol.ContainingType));
					if (outside)
					{
						outsideType[symbol] = outsideType.TryGetValue(symbol, out int o) ? o + 1 : 1;
					}
					if (symbol is IFieldSymbol && IsWrite(name) && !InsideConstructorOrInitializer(name, symbol))
					{
						writes[symbol] = writes.TryGetValue(symbol, out int w) ? w + 1 : 1;
					}
				}
			}
		}
		return counts;
	}

	// Тесты видят мод через метаданные — их символы не равны символам компиляции мода. Без пересчёта
	// по имени ссылки из patchtest не засчитывались бы, и члены, используемые только из тестов,
	// ложно попадали в «Нигде не используется»/«можно private».
	private static ISymbol MapToMod(ISymbol symbol, CSharpCompilation mod)
	{
		if (symbol is INamedTypeSymbol type)
		{
			return mod.GetTypeByMetadataName(MetadataName(type));
		}
		INamedTypeSymbol declaring = symbol.ContainingType?.OriginalDefinition;
		INamedTypeSymbol modType = declaring == null ? null : mod.GetTypeByMetadataName(MetadataName(declaring));
		if (modType == null)
		{
			return null; // собственный член patchtest или библиотеки — символ мода не нужен
		}
		// перегрузки не различаем: для подсчёта ссылок завышенное использование безопаснее заниженного
		return modType.GetMembers(symbol.Name).FirstOrDefault(member => member.Kind == symbol.Kind);
	}

	// Полное имя типа в метаданных («Ns.Outer+Inner`1») для GetTypeByMetadataName:
	// суффикс арности уже входит в ISymbol.MetadataName, вложенные типы идут через «+»,
	// пространства имён — через «.». Готового GetMetadataName() в публичном API Roslyn
	// нет, поэтому имя собирается из частей.
	private static string MetadataName(INamedTypeSymbol type)
	{
		string name = type.MetadataName;
		for (INamedTypeSymbol outer = type.ContainingType; outer != null; outer = outer.ContainingType)
		{
			name = $"{outer.MetadataName}+{name}";
		}
		for (INamespaceSymbol ns = type.ContainingNamespace; ns != null && !ns.IsGlobalNamespace; ns = ns.ContainingNamespace)
		{
			name = $"{ns.Name}.{name}";
		}
		return name;
	}

	private static INamedTypeSymbol OutermostType(INamedTypeSymbol type)
	{
		while (type?.ContainingType != null)
		{
			type = type.ContainingType;
		}
		return type;
	}

	private static bool IsWrite(SimpleNameSyntax name)
	{
		SyntaxNode node = name.Parent is MemberAccessExpressionSyntax access && access.Name == name ? access : name;
		return node.Parent switch
		{
			AssignmentExpressionSyntax assignment => assignment.Left == node,
			PrefixUnaryExpressionSyntax prefix => prefix.IsKind(SyntaxKind.PreIncrementExpression) || prefix.IsKind(SyntaxKind.PreDecrementExpression),
			// x! — тоже PostfixUnary, но не запись: сверяем вид операции
			PostfixUnaryExpressionSyntax postfix => postfix.IsKind(SyntaxKind.PostIncrementExpression) || postfix.IsKind(SyntaxKind.PostDecrementExpression),
			// «in» и аргумент без модификатора — чтение, запись только через ref/out
			ArgumentSyntax argument => argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) || argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword),
			_ => false,
		};
	}

	private static bool InsideConstructorOrInitializer(SyntaxNode node, ISymbol field)
	{
		foreach (SyntaxNode ancestor in node.Ancestors())
		{
			// запись внутри лямбды/анонимного метода/локальной функции отложена — конструктором
			// и инициализатором поля не считается (readonly присваивать там нельзя, вышло бы CS0191)
			if (ancestor is LambdaExpressionSyntax or AnonymousMethodExpressionSyntax or LocalFunctionStatementSyntax)
			{
				return false;
			}
			if (ancestor is ConstructorDeclarationSyntax constructor)
			{
				return constructor.Modifiers.Any(SyntaxKind.StaticKeyword) == field.IsStatic;
			}
			if (ancestor is VariableDeclaratorSyntax && ancestor.Parent?.Parent is FieldDeclarationSyntax)
			{
				return true;
			}
			if (ancestor is BaseMethodDeclarationSyntax || ancestor is AccessorDeclarationSyntax)
			{
				return false;
			}
		}
		return false;
	}

	// ── повторяющийся код ────────────────────────────────────────────────────

	// Пары методов длиннее 10 строк, у которых 85% строк (без пробелов) совпадают.
	private static void Duplicates(CSharpCompilation compilation, Report report)
	{
		var methods = new List<(string Where, HashSet<string> Lines, int Count)>();
		foreach (SyntaxTree tree in compilation.SyntaxTrees)
		{
			foreach (BaseMethodDeclarationSyntax method in tree.GetRoot().DescendantNodes().OfType<BaseMethodDeclarationSyntax>())
			{
				if (method.Body == null || Lines(method.Body) < 10)
				{
					continue;
				}
				var lines = new HashSet<string>(method.Body.ToString().Split((char)10).Select(l => Regex.Replace(l, @"\s+", ""))
					.Where(l => l.Length > 3 && l != "{" && l != "}" && l != "try" && !l.StartsWith("//")));
				if (lines.Count >= 8)
				{
					methods.Add(($"{Where(method)} {TypeNameOf(method)}.{NameOf(method)}", lines, lines.Count));
				}
			}
		}
		for (int i = 0; i < methods.Count; i++)
		{
			for (int j = i + 1; j < methods.Count; j++)
			{
				int smaller = Math.Min(methods[i].Count, methods[j].Count);
				int larger = Math.Max(methods[i].Count, methods[j].Count);
				if (smaller < larger * 0.85)
				{
					continue;
				}
				int common = methods[i].Lines.Count(methods[j].Lines.Contains);
				if (common >= larger * 0.85)
				{
					report.Add("Почти одинаковые методы (85%+ совпадающих строк)",
						$"{common}/{larger}  {methods[i].Where}  ≈  {methods[j].Where}");
				}
			}
		}
	}

	// ── константы, подставленные декомпилятором ──────────────────────────────

	// Декомпилятор подставляет значение const на место каждого использования: в коде стоит «5»
	// или "VTMP.IsHost", а объявленная константа висит без ссылок. Находка — неиспользуемая
	// константа и число литералов с тем же значением в её типе.
	private static void InlinedConstants(CSharpCompilation compilation, Dictionary<ISymbol, int> references, Report report)
	{
		foreach (SyntaxTree tree in compilation.SyntaxTrees)
		{
			SemanticModel model = compilation.GetSemanticModel(tree);
			foreach (VariableDeclaratorSyntax variable in tree.GetRoot().DescendantNodes().OfType<VariableDeclaratorSyntax>())
			{
				if (!(model.GetDeclaredSymbol(variable) is IFieldSymbol { IsConst: true } field) || references.ContainsKey(field)
					|| !field.HasConstantValue || field.ConstantValue == null)
				{
					continue;
				}
				object value = field.ConstantValue;
				int occurrences = 0;
				var places = new List<string>();
				foreach (SyntaxReference declaration in field.ContainingType.DeclaringSyntaxReferences)
				{
					SyntaxNode typeNode = declaration.GetSyntax();
					SemanticModel typeModel = compilation.GetSemanticModel(typeNode.SyntaxTree);
					foreach (LiteralExpressionSyntax literal in typeNode.DescendantNodes().OfType<LiteralExpressionSyntax>())
					{
						if (literal.Ancestors().Contains(variable))
						{
							continue;
						}
						Optional<object> constant = typeModel.GetConstantValue(literal);
						if (constant.HasValue && Equals(constant.Value, value))
						{
							occurrences++;
							if (places.Count < 3)
							{
								places.Add($"{Path.GetFileName(literal.SyntaxTree.FilePath)}:{literal.GetLocation().GetLineSpan().StartLinePosition.Line + 1}");
							}
						}
					}
				}
				string shown = value is string text ? $"\"{text}\"" : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
				report.Add(occurrences > 0 ? "Константа объявлена, но её значение вписано в код литералом (подстановка декомпилятора)"
						: "Константа объявлена и нигде не используется",
					$"{Where(variable)} {field.ContainingType.Name}.{field.Name} = {shown}: литерал в типе ×{occurrences} {string.Join(", ", places)}");
			}
		}
	}

	// ── размеры и сложность ──────────────────────────────────────────────────

	private static void MethodMetrics(SyntaxNode root, Report report)
	{
		foreach (SyntaxNode method in root.DescendantNodes().Where(n => n is BaseMethodDeclarationSyntax || n is LocalFunctionStatementSyntax
			|| (n is AccessorDeclarationSyntax accessor && accessor.Body != null)))
		{
			SyntaxNode body = method switch
			{
				BaseMethodDeclarationSyntax m => (SyntaxNode)m.Body ?? m.ExpressionBody,
				LocalFunctionStatementSyntax l => (SyntaxNode)l.Body ?? l.ExpressionBody,
				AccessorDeclarationSyntax a => a.Body,
				_ => null,
			};
			if (body == null)
			{
				continue;
			}
			int lines = Lines(body);
			int complexity = 1 + body.DescendantNodes(n => n == body || !(n is LocalFunctionStatementSyntax)).Count(n =>
				n is IfStatementSyntax || n is ConditionalExpressionSyntax || n is CaseSwitchLabelSyntax || n is CasePatternSwitchLabelSyntax
				|| n is SwitchExpressionArmSyntax || n is ForStatementSyntax || n is ForEachStatementSyntax || n is WhileStatementSyntax
				|| n is DoStatementSyntax || n is CatchClauseSyntax
				|| (n is BinaryExpressionSyntax b && (b.IsKind(SyntaxKind.LogicalAndExpression) || b.IsKind(SyntaxKind.LogicalOrExpression)
					|| b.IsKind(SyntaxKind.CoalesceExpression))));
			int depth = 0;
			foreach (SyntaxNode node in body.DescendantNodes())
			{
				if (node is BlockSyntax)
				{
					int d = node.Ancestors().TakeWhile(a => a != body).Count(a => a is BlockSyntax);
					depth = Math.Max(depth, d);
				}
			}
			int parameters = method switch
			{
				BaseMethodDeclarationSyntax m => m.ParameterList.Parameters.Count,
				LocalFunctionStatementSyntax l => l.ParameterList.Parameters.Count,
				_ => 0,
			};
			string what = $"{Where(method)} {TypeNameOf(method)}.{NameOf(method)}";
			if (lines > 80)
			{
				report.Add("Методы длиннее 80 строк", $"{lines,4} строк  {what}");
			}
			if (complexity > 20)
			{
				report.Add("Методы со сложностью > 20 (ветвления + && || ??)", $"{complexity,4}  {what}");
			}
			if (depth > 4)
			{
				report.Add("Вложенность блоков глубже 4", $"{depth,2}  {what}");
			}
			if (parameters > 5)
			{
				report.Add("Больше 5 параметров", $"{parameters,2}  {what}");
			}
		}
		foreach (BaseTypeDeclarationSyntax type in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
		{
			if (type is TypeDeclarationSyntax declaration && declaration.Parent is not TypeDeclarationSyntax)
			{
				int staticMutable = declaration.Members.OfType<FieldDeclarationSyntax>().Count(f => f.Modifiers.Any(SyntaxKind.StaticKeyword)
					&& !f.Modifiers.Any(SyntaxKind.ReadOnlyKeyword) && !f.Modifiers.Any(SyntaxKind.ConstKeyword));
				if (staticMutable >= 8)
				{
					report.Add("Типы с 8+ изменяемыми статическими полями (глобальное состояние)", $"{staticMutable,3}  {Where(type)} {type.Identifier.Text}");
				}
			}
		}
	}

	// ── использование членов ─────────────────────────────────────────────────

	private static bool IsCalledFromOutside(ISymbol symbol, HashSet<string> literals)
	{
		if (literals.Contains(symbol.Name))
		{
			return true; // имя в строке: отражение, Harmony, SendMessage и т.п.
		}
		if (symbol is IMethodSymbol method)
		{
			if (method.IsOverride || method.MethodKind != MethodKind.Ordinary || HarmonyMethodNames.Contains(method.Name)
				|| UnityMessages.Contains(method.Name) || method.Name == "Main")
			{
				return true;
			}
			if (method.GetAttributes().Any())
			{
				return true;
			}
		}
		if (symbol is IPropertySymbol { IsOverride: true })
		{
			return true;
		}
		INamedTypeSymbol type = symbol.ContainingType;
		if (type != null && type.AllInterfaces.Any(i => i.GetMembers().Any(m =>
			SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(m), symbol))))
		{
			return true;
		}
		return false;
	}

	private static bool LooksSerialized(ISymbol symbol)
	{
		// публичные поля и свойства DTO/настроек читает и пишет Newtonsoft.Json по имени
		INamedTypeSymbol type = symbol.ContainingType;
		if (type == null || symbol.DeclaredAccessibility != Accessibility.Public || !(symbol is IFieldSymbol || symbol is IPropertySymbol))
		{
			return false;
		}
		return type.Name.EndsWith("Dto") || type.Name == "NetMessage" || type.Name.EndsWith("Data") || type.Name.EndsWith("Record")
			|| type.Name.EndsWith("Entry") || type.Name.EndsWith("Binding") || type.Name.EndsWith("Rules") || type.Name == "PeerInfo"
			|| type.Name.EndsWith("Packet") || type.Name.EndsWith("State") || type.Name.EndsWith("Info");
	}

	private static void MembersUsage(SemanticModel model, SyntaxNode root, Report report, Dictionary<ISymbol, int> references,
		Dictionary<ISymbol, int> outsideType, Dictionary<ISymbol, int> writes, HashSet<string> literals)
	{
		foreach (MemberDeclarationSyntax member in root.DescendantNodes().OfType<MemberDeclarationSyntax>())
		{
			IEnumerable<ISymbol> symbols = member switch
			{
				FieldDeclarationSyntax field => field.Declaration.Variables.Select(v => model.GetDeclaredSymbol(v)),
				MethodDeclarationSyntax or PropertyDeclarationSyntax or EventDeclarationSyntax or BaseTypeDeclarationSyntax
					=> new[] { model.GetDeclaredSymbol(member) },
				_ => Array.Empty<ISymbol>(),
			};
			foreach (ISymbol symbol in symbols.Where(s => s != null))
			{
				if (symbol is INamedTypeSymbol && symbol.ContainingType == null)
				{
					continue; // типы верхнего уровня: их ищут по файлам, не здесь
				}
				references.TryGetValue(symbol, out int used);
				outsideType.TryGetValue(symbol, out int usedOutside);
				string what = $"{Where(member)} {symbol.ContainingType?.Name}.{symbol.Name}";
				bool external = IsCalledFromOutside(symbol, literals) || LooksSerialized(symbol);
				if (used == 0 && !external && !(symbol is IFieldSymbol { IsConst: true } && symbol.DeclaredAccessibility == Accessibility.Public))
				{
					string kind = symbol.DeclaredAccessibility == Accessibility.Private ? "private" : symbol.DeclaredAccessibility.ToString().ToLowerInvariant();
					report.Add("Нигде не используется (кроме отражения и Harmony)", $"{kind,-9} {symbol.Kind,-9} {what}");
				}
				else if (used > 0 && usedOutside == 0 && !external && symbol.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal
					&& !(symbol is INamedTypeSymbol))
				{
					report.Add("public/internal, но используется только внутри своего типа (можно private)", $"{symbol.Kind,-9} {what}");
				}
				if (symbol is IFieldSymbol { IsReadOnly: false, IsConst: false } field && !external && used > 0
					&& !writes.ContainsKey(symbol) && field.DeclaredAccessibility != Accessibility.Public
					&& !(field.Type.IsValueType && field.Type.TypeKind == TypeKind.Struct && !field.Type.IsReadOnly && field.Type.SpecialType == SpecialType.None))
				{
					report.Add("Поле пишется только при объявлении/в конструкторе (можно readonly)", what);
				}
			}
		}
	}

	// ── обороты ──────────────────────────────────────────────────────────────

	private static readonly HashSet<string> CodeParameterNames = new(StringComparer.OrdinalIgnoreCase)
	{
		"kind", "scope", "stage", "code", "phase", "mode", "state", "resultCode", "reason", "category", "status", "lane"
	};

	private static void Idioms(SemanticModel model, SyntaxNode root, Report report)
	{
		foreach (SyntaxNode node in root.DescendantNodes())
		{
			switch (node)
			{
				case BinaryExpressionSyntax binary when (binary.IsKind(SyntaxKind.BitwiseAndExpression) || binary.IsKind(SyntaxKind.BitwiseOrExpression))
					&& model.GetTypeInfo(binary.Left).Type?.SpecialType == SpecialType.System_Boolean
					&& model.GetTypeInfo(binary.Right).Type?.SpecialType == SpecialType.System_Boolean:
					report.Add("& и | между bool (декомпилятор вместо && и ||)", $"{Where(binary)} {Short(binary)}");
					break;
				case ParenthesizedLambdaExpressionSyntax lambda when lambda.ParameterList.Parameters.Any(p => p.Type != null):
					report.Add("Типы параметров лямбды выписаны явно (декомпилятор)", $"{Where(lambda)} {Short(lambda.ParameterList)}");
					break;
				case CastExpressionSyntax cast when model.GetTypeInfo(cast.Expression).Type?.TypeKind == TypeKind.Enum
					&& model.GetTypeInfo(cast).Type?.SpecialType is SpecialType.System_Int32 or SpecialType.System_Byte or SpecialType.System_Int64
					&& (cast.Parent is BinaryExpressionSyntax || cast.Parent is IsPatternExpressionSyntax || cast.Parent is SwitchStatementSyntax
						|| cast.Parent is ParenthesizedExpressionSyntax { Parent: BinaryExpressionSyntax }):
					report.Add("Enum сравнивается как число", $"{Where(cast)} {Short(cast.Parent)}");
					break;
				case ArgumentSyntax argument when argument.Expression is LiteralExpressionSyntax literal
					&& literal.IsKind(SyntaxKind.NumericLiteralExpression) && literal.Token.ValueText is not ("0" or "1" or "-1")
					&& argument.Parent?.Parent is InvocationExpressionSyntax or ObjectCreationExpressionSyntax:
					{
						var invoked = model.GetSymbolInfo(argument.Parent.Parent).Symbol as IMethodSymbol;
						IParameterSymbol parameter = invoked == null ? null : ParameterFor(invoked, argument);
						if (parameter != null && CodeParameterNames.Contains(parameter.Name))
						{
							report.Add("Числовой код вместо имени (аргумент kind/scope/code/…)",
								$"{Where(argument)} {invoked.ContainingType.Name}.{invoked.Name}({parameter.Name}: {literal.Token.Text})");
						}
						break;
					}
				case BinaryExpressionSyntax compare when (compare.IsKind(SyntaxKind.EqualsExpression) || compare.IsKind(SyntaxKind.NotEqualsExpression))
					&& compare.Right is LiteralExpressionSyntax number && number.IsKind(SyntaxKind.NumericLiteralExpression)
					&& number.Token.ValueText is not ("0" or "1" or "-1")
					&& Regex.IsMatch(compare.Left.ToString(), @"(Kind|Scope|Stage|Code|Phase|Mode|State|Status|Lane|Category|kind|scope|stage|code|phase|mode|state|status)\)?$"):
					report.Add("Числовой код вместо имени (сравнение kind/scope/stage/…)", $"{Where(compare)} {Short(compare)}");
					break;
				case IfStatementSyntax { Statement: BlockSyntax { Statements.Count: 1 } inner } outer
					when inner.Statements[0] is IfStatementSyntax { Else: null } && outer.Else == null:
					report.Add("if внутри if без else (можно слить через &&)", Where(outer));
					break;
				case AccessorDeclarationSyntax { Body.Statements.Count: 1 } accessor when accessor.Keyword.IsKind(SyntaxKind.GetKeyword)
					&& accessor.Body.Statements[0] is ReturnStatementSyntax:
					report.Add("Геттер из одного return (можно => …)", $"{Where(accessor)} {TypeNameOf(accessor)}.{NameOf(accessor)}");
					break;
			}
		}
	}

	private static IParameterSymbol ParameterFor(IMethodSymbol method, ArgumentSyntax argument)
	{
		if (argument.NameColon != null)
		{
			return method.Parameters.FirstOrDefault(p => p.Name == argument.NameColon.Name.Identifier.Text);
		}
		int index = ((ArgumentListSyntax)argument.Parent).Arguments.IndexOf(argument);
		return index < method.Parameters.Length ? method.Parameters[index] : null;
	}

	private static string Short(SyntaxNode node)
	{
		string text = Regex.Replace(node.ToString(), @"\s+", " ");
		return text.Length > 110 ? text.Substring(0, 110) + "…" : text;
	}

	// ── отражение ────────────────────────────────────────────────────────────

	private static readonly HashSet<string> ReflectionMethods = new()
	{
		"GetField", "GetProperty", "GetMethod", "GetEvent", "GetNestedType", "Field", "Property", "Method", "DeclaredField",
		"DeclaredProperty", "DeclaredMethod", "FieldRefAccess", "PropertyGetter", "PropertySetter", "TypeByName", "Constructor"
	};

	private static void Reflection(SemanticModel model, SyntaxNode root, Report report)
	{
		foreach (InvocationExpressionSyntax invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
		{
			string name = invocation.Expression switch
			{
				MemberAccessExpressionSyntax access => access.Name.Identifier.Text,
				IdentifierNameSyntax identifier => identifier.Identifier.Text,
				_ => null,
			};
			if (name == null || !ReflectionMethods.Contains(name))
			{
				continue;
			}
			ArgumentSyntax literalArgument = invocation.ArgumentList.Arguments.FirstOrDefault(a => a.Expression is LiteralExpressionSyntax l
				&& l.IsKind(SyntaxKind.StringLiteralExpression));
			if (literalArgument == null || !(model.GetSymbolInfo(invocation).Symbol is IMethodSymbol method)
				|| !(method.ContainingNamespace.ToDisplayString().StartsWith("System") || method.ContainingType.Name == "AccessTools"))
			{
				continue;
			}
			string member = ((LiteralExpressionSyntax)literalArgument.Expression).Token.ValueText;
			// на какой тип смотрим: typeof(X) в вызове или перед ним
			TypeOfExpressionSyntax typeOf = invocation.DescendantNodes().OfType<TypeOfExpressionSyntax>().FirstOrDefault();
			ITypeSymbol target = typeOf != null ? model.GetTypeInfo(typeOf.Type).Type : null;
			string targetName = target?.ToDisplayString() ?? "(тип вычисляется)";
			bool own = target != null && target.ContainingNamespace.ToDisplayString().StartsWith("VoxelTycoonMP");
			report.Add(own ? "Отражение в СОБСТВЕННЫЙ код мода (можно обратиться напрямую)" : "Отражение в код игры по строковому имени",
				$"{Where(invocation)} {targetName}.{member}");
		}
	}

	// ── исключения ───────────────────────────────────────────────────────────

	private static void Exceptions(SyntaxNode root, Report report)
	{
		foreach (CatchClauseSyntax clause in root.DescendantNodes().OfType<CatchClauseSyntax>())
		{
			var statements = clause.Block.Statements;
			bool onlyLog = statements.Count > 0 && statements.All(s => s is ReturnStatementSyntax || s is BreakStatementSyntax
				|| s is ContinueStatementSyntax || (s is ExpressionStatementSyntax e && Regex.IsMatch(e.ToString(), @"^MpLog\.(Dbg|Swallowed)\(")));
			string kind = statements.Count == 0 ? "пустой"
				: statements.Any(s => s is ThrowStatementSyntax) ? "с пробросом"
				: onlyLog ? "только в отладочный лог"
				: "с обработкой";
			report.Add($"catch: {kind}", Where(clause));
			string method = clause.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.Text ?? "";
			bool applyPath = Regex.IsMatch(method, @"^(Apply|TryApply|Handle|Execute|Remove|Build|Rebuild|Restore)");
			// законные исходы в пути применения: MpOpContext (частичное применение/отказ)
			// либо MpLog.Swallowed С КОММЕНТАРИЕМ, почему случай безвреден (задокументированное
			// исключение). Swallowed без комментария — всё ещё долг: читателю не объяснено
			bool swallowedDocumented = clause.Block.ToString().Contains("MpLog.Swallowed") && HasComment(clause);
			if (applyPath && onlyLog && !clause.Block.ToString().Contains("MpOpContext") && !swallowedDocumented)
			{
				report.Add("catch в пути применения операции только пишет в отладочный лог (операция считается успешной)",
					$"{Where(clause)} {TypeNameOf(clause)}.{method}");
			}
		}
	}

	// комментарий у catch: перед ключевым словом, перед блоком или над первым утверждением
	private static bool HasComment(CatchClauseSyntax clause)
	{
		bool own = HasCommentTrivia(clause.GetLeadingTrivia());
		bool block = HasCommentTrivia(clause.Block.GetLeadingTrivia());
		bool first = clause.Block.Statements.Count > 0 && HasCommentTrivia(clause.Block.Statements[0].GetLeadingTrivia());
		return own || block || first;
	}

	private static bool HasCommentTrivia(SyntaxTriviaList trivia)
	{
		return trivia.Any(t => t.IsKind(SyntaxKind.SingleLineCommentTrivia) || t.IsKind(SyntaxKind.MultiLineCommentTrivia));
	}

	// ── комментарии ──────────────────────────────────────────────────────────

	// границы слов в обеих раскладках: иначе «ревью» находилось внутри «превью»,
	// а «раунд» — внутри «раунд-трипа» (это термины, не история правок)
	private static readonly Regex Provenance = new(
		@"(?<![\wа-яА-ЯёЁ])(аудит|АУДИТ|раунд|Раунд|[Фф]аза \d|план[а]? фазы|баг-лист|ревью|[Ээ]тап \d|\bv\d{2,3}\b|(?<![\w&])#\d{1,3}\b|\b20\d\d-\d\d-\d\d\b|\bround \d|\bR\d\d\b)(?![\wа-яА-ЯёЁ-])"
		// метки с дефисом и номером пункта (АУДИТ-B3/12, АУДИТ-Ф1) и ссылки на прогоны проверки
		// («верификация №7», «верификация 2026-09-21»): общий шаблон выше их пропускает из-за дефиса
		+ @"|(?<![\wа-яА-ЯёЁ])(АУДИТ|[Аа]удит)-[A-Za-zА-Яа-я]?\d|[Вв]ерификаци[яи] (№\s?\d|20\d\d)|\bv\d{2,3}-фикс");

	// слово целиком (без дефиса): «clientа», «супersedable»; «JSON-ом» и «Harmony-патч» — не находки
	private static readonly Regex MixedScript = new(@"(?<![\w-])(?=\w*[а-яА-ЯёЁ])(?=\w*[a-zA-Z])\w+(?![\w-])");

	private static void Comments(SyntaxNode root, Report report)
	{
		foreach (SyntaxTrivia trivia in root.DescendantTrivia(descendIntoTrivia: true))
		{
			if (!trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) && !trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)
				&& !trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia))
			{
				continue;
			}
			string text = trivia.ToString();
			string where = $"{Where(trivia.Token.Parent)}";
			Match provenance = Provenance.Match(text);
			if (provenance.Success)
			{
				report.Add("История правок в комментарии (аудит, раунд, фаза, #N, дата, версия)",
					$"{where} «{provenance.Value}» {Regex.Replace(text, @"\s+", " ").Substring(0, Math.Min(90, Regex.Replace(text, @"\s+", " ").Length))}");
			}
			foreach (Match word in MixedScript.Matches(text))
			{
				report.Add("Слово из смеси кириллицы и латиницы (опечатка или слипшийся термин)", $"{where} «{word.Value}»");
			}
			if (Regex.IsMatch(text, @"\b(TODO|FIXME|HACK|XXX)\b|заглушк|временн|костыл", RegexOptions.IgnoreCase))
			{
				report.Add("TODO / заглушка / временное решение", $"{where} {Regex.Replace(text, @"\s+", " ").Substring(0, Math.Min(100, Regex.Replace(text, @"\s+", " ").Length))}");
			}
		}
	}
}
