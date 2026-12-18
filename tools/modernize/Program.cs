// Переписывание декомпиляторских оборотов, для которого нужны типы (семантическая модель).
//
//     dotnet run --project tools/modernize -c Release -- nullcond [--check]
//     dotnet run --project tools/modernize -c Release -- interpolate [--check]
//     dotnet run --project tools/modernize -c Release -- suffixes [--check]
//
// nullcond     (x != null) ? x.Y : null  ->  x?.Y ;  (x != null) ? x.Count : 0  ->  x?.Count ?? 0
//              Только там, где != — обычное сравнение ссылки. У объектов Unity оператор
//              переопределён («уничтожен» == null), и ?. ведёт себя иначе — такие места не трогаются.
// interpolate  "a=" + a + ", b=" + b.ToString("F1")  ->  $"a={a}, b={b:F1}"
// qualified    System.Text.StringBuilder  ->  StringBuilder (+ using, если имя ни с чем не спутать)
// negcmp       !(a < b)  ->  a >= b   (сравнения чисел; при NaN результат другой)
// ternary      (a != b) ? x : y  ->  a != b ? x : y
// suffixes     0L, 1uL  ->  0, 1 там, где литерал и так приводится к нужному типу
//              (тип выражения и выбранная перегрузка не меняются).
//
// members <файл.cs>   список членов главного типа файла: номер, число строк, имя
// audit <отчёт.txt>   опись оставшегося: сложность, неиспользуемое, отражение, обороты (Audit.cs)
// split <план.txt>    разнести большой класс по partial-файлам (формат — в Splitter.cs)
//
// Каждая команда делает один проход по самым внешним выражениям; вложенные подхватывает
// повторный запуск. Запускать до «0 changed».
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

internal static class Program
{
	private static int Main(string[] args)
	{
		if (args.Length < 1)
		{
			Console.Error.WriteLine("usage: modernize nullcond|interpolate|qualified|negcmp|ternary|suffixes [--check]");
			return 2;
		}
		bool check = args.Contains("--check");
		if ((args[0] == "members" || args[0] == "audit" || args[0] == "split") && args.Length < 2)
		{
			Console.Error.WriteLine("usage: modernize members <файл.cs> | audit <отчёт.txt> | split <план.txt>");
			return 2;
		}
		if (args[0] == "members")
		{
			return Splitter.ListMembers(args[1], args.Length > 2 ? args[2] : null);
		}
		if (args[0] == "audit")
		{
			return Audit.Run(args[1]);
		}
		if (args[0] == "split")
		{
			return Splitter.Split(args[1]);
		}
		CSharpCompilation compilation = ModWorkspace.Load(out Dictionary<SyntaxTree, SourceFile> files);
		if (ModWorkspace.ReportErrors(compilation))
		{
			return 1;
		}
		int changed = 0;
		foreach (SyntaxTree tree in compilation.SyntaxTrees)
		{
			SemanticModel model = compilation.GetSemanticModel(tree);
			SyntaxNode root = tree.GetRoot();
			var edits = new List<(int Start, int Length, string Text)>();
			switch (args[0])
			{
				case "nullcond":
					CollectNullConditional(model, root, edits);
					break;
				case "interpolate":
					if (!files[tree].Relative.EndsWith("MpStrings.cs"))
					{
						CollectInterpolation(model, root, edits);
					}
					break;
				case "qualified":
					CollectQualifiedNames(model, root, edits);
					break;
				case "negcmp":
					CollectNegatedComparisons(model, root, edits);
					break;
				case "ternary":
					CollectTernaryParens(root, edits);
					break;
				case "suffixes":
					CollectSuffixes(model, root, edits);
					break;
				default:
					Console.Error.WriteLine("unknown command " + args[0]);
					return 2;
			}
			changed += edits.Count;
			if (edits.Count > 0 && !check)
			{
				files[tree].Apply(edits);
			}
		}
		Console.WriteLine($"{args[0]}: {changed} changed{(check ? " (check only)" : "")}");
		return 0;
	}

	private static ExpressionSyntax Unwrap(ExpressionSyntax expression)
	{
		while (expression is ParenthesizedExpressionSyntax parenthesized)
		{
			expression = parenthesized.Expression;
		}
		return expression;
	}

	private static bool InsideAny(SyntaxNode node, List<TextSpan> taken)
	{
		return taken.Any(span => span.Contains(node.Span));
	}

	private static bool InheritsUnityObject(ITypeSymbol type)
	{
		for (ITypeSymbol current = type; current != null; current = current.BaseType)
		{
			if (current.Name == "Object" && current.ContainingNamespace?.ToDisplayString() == "UnityEngine")
			{
				return true;
			}
		}
		return false;
	}

	// ── x != null ? x.Y : null ───────────────────────────────────────────────

	private static void CollectNullConditional(SemanticModel model, SyntaxNode root, List<(int, int, string)> edits)
	{
		var taken = new List<TextSpan>();
		foreach (ConditionalExpressionSyntax conditional in root.DescendantNodes().OfType<ConditionalExpressionSyntax>())
		{
			if (InsideAny(conditional, taken))
			{
				continue;
			}
			string replacement = NullConditionalFor(model, conditional);
			if (replacement != null)
			{
				edits.Add((conditional.SpanStart, conditional.Span.Length, replacement));
				taken.Add(conditional.Span);
			}
		}
	}

	private static string NullConditionalFor(SemanticModel model, ConditionalExpressionSyntax conditional)
	{
		if (!(Unwrap(conditional.Condition) is BinaryExpressionSyntax test)
			|| !(test.IsKind(SyntaxKind.NotEqualsExpression) || test.IsKind(SyntaxKind.EqualsExpression)))
		{
			return null;
		}
		ExpressionSyntax subject;
		if (test.Right.IsKind(SyntaxKind.NullLiteralExpression))
		{
			subject = Unwrap(test.Left);
		}
		else if (test.Left.IsKind(SyntaxKind.NullLiteralExpression))
		{
			subject = Unwrap(test.Right);
		}
		else
		{
			return null;
		}
		// проверяемое выражение читается один раз вместо двух — оно не должно ничего вызывать
		if (subject.DescendantNodesAndSelf().Any(n => n is InvocationExpressionSyntax || n is ObjectCreationExpressionSyntax
			|| n is AssignmentExpressionSyntax || n is AwaitExpressionSyntax || n is ElementAccessExpressionSyntax))
		{
			return null;
		}
		ITypeSymbol subjectType = model.GetTypeInfo(subject).Type;
		if (subjectType == null || subjectType.IsValueType || subjectType.TypeKind == TypeKind.TypeParameter
			|| subjectType.TypeKind == TypeKind.Pointer || InheritsUnityObject(subjectType))
		{
			return null;
		}
		// переопределённый == вне библиотек .NET (игра, Unity) может значить не «ссылка пуста»
		if (model.GetSymbolInfo(test).Symbol is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator } op)
		{
			string assembly = op.ContainingAssembly?.Name ?? "";
			if (assembly != "mscorlib" && !assembly.StartsWith("System"))
			{
				return null;
			}
		}
		bool notNull = test.IsKind(SyntaxKind.NotEqualsExpression);
		ExpressionSyntax access = Unwrap(notNull ? conditional.WhenTrue : conditional.WhenFalse);
		ExpressionSyntax fallback = Unwrap(notNull ? conditional.WhenFalse : conditional.WhenTrue);
		// ветка «не null» должна быть обращением к самому проверяемому выражению: x.Y, x.M(…), x[i], x.A.B
		ExpressionSyntax receiver = access;
		while (true)
		{
			ExpressionSyntax inner = receiver switch
			{
				MemberAccessExpressionSyntax member when member.IsKind(SyntaxKind.SimpleMemberAccessExpression) => member.Expression,
				InvocationExpressionSyntax invocation => invocation.Expression,
				ElementAccessExpressionSyntax element => element.Expression,
				_ => null,
			};
			if (inner == null)
			{
				return null;
			}
			if (SyntaxFactory.AreEquivalent(inner, subject) && !(receiver is InvocationExpressionSyntax))
			{
				break;
			}
			receiver = inner;
		}
		// расширяющий метод x.Ext() вызывается и для null — ?. это изменил бы
		foreach (InvocationExpressionSyntax invocation in access.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
		{
			if (invocation.Expression is MemberAccessExpressionSyntax called && SyntaxFactory.AreEquivalent(called.Expression, subject)
				&& model.GetSymbolInfo(invocation).Symbol is IMethodSymbol { IsExtensionMethod: true })
			{
				return null;
			}
		}
		string subjectText = subject.ToString();
		string suffix = access.ToString().Substring(subjectText.Length);
		if (!access.ToString().StartsWith(subjectText) || (suffix[0] != '.' && suffix[0] != '['))
		{
			return null;
		}
		string lifted = subjectText + "?" + suffix;
		ITypeSymbol accessType = model.GetTypeInfo(access).Type;
		if (accessType == null || accessType.TypeKind == TypeKind.Pointer || accessType.SpecialType == SpecialType.System_Void)
		{
			return null;
		}
		bool fallbackIsNull = fallback.IsKind(SyntaxKind.NullLiteralExpression)
			|| (fallback.IsKind(SyntaxKind.DefaultLiteralExpression) && !accessType.IsValueType);
		if (fallbackIsNull)
		{
			// у значимого типа x?.Y даёт Nullable<T>; исходное выражение тоже было Nullable<T> (иначе null не подошёл бы)
			return lifted;
		}
		// значение по умолчанию: годится только для необнуляемого значимого типа — иначе
		// x?.Y ?? d подставит d и тогда, когда x есть, а Y == null
		bool plainValue = accessType.IsValueType && accessType.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T;
		ITypeSymbol fallbackType = model.GetTypeInfo(fallback).Type;
		if (!plainValue || fallbackType == null || !SymbolEqualityComparer.Default.Equals(fallbackType, accessType))
		{
			return null;
		}
		bool simpleFallback = fallback is LiteralExpressionSyntax || fallback is IdentifierNameSyntax || fallback is MemberAccessExpressionSyntax
			|| fallback is InvocationExpressionSyntax || fallback is ElementAccessExpressionSyntax || fallback is PrefixUnaryExpressionSyntax
			|| fallback is CastExpressionSyntax || fallback is DefaultExpressionSyntax || fallback is ObjectCreationExpressionSyntax;
		return lifted + " ?? " + (simpleFallback ? fallback.ToString() : "(" + fallback + ")");
	}

	// ── "a" + b + "c" -> $"a{b}c" ────────────────────────────────────────────

	private static bool IsStringConcat(SemanticModel model, ExpressionSyntax expression)
	{
		return expression is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.AddExpression)
			&& model.GetTypeInfo(binary).Type?.SpecialType == SpecialType.System_String;
	}

	private static void CollectInterpolation(SemanticModel model, SyntaxNode root, List<(int, int, string)> edits)
	{
		var taken = new List<TextSpan>();
		foreach (BinaryExpressionSyntax chain in root.DescendantNodes().OfType<BinaryExpressionSyntax>())
		{
			if (!IsStringConcat(model, chain) || InsideAny(chain, taken)
				|| (chain.Parent is BinaryExpressionSyntax parent && parent.Left == chain && IsStringConcat(model, parent)))
			{
				continue; // не строка, уже взято внешней цепочкой или это не вершина цепочки
			}
			string replacement = InterpolationFor(model, chain);
			if (replacement != null)
			{
				edits.Add((chain.SpanStart, chain.Span.Length, replacement));
				taken.Add(chain.Span);
			}
		}
	}

	private static string InterpolationFor(SemanticModel model, BinaryExpressionSyntax chain)
	{
		// константа (const-поле, атрибут, подпись case) должна остаться константой
		if (model.GetConstantValue(chain).HasValue
			|| chain.Ancestors().Any(a => a is AttributeSyntax))
		{
			return null;
		}
		var operands = new List<ExpressionSyntax>();
		ExpressionSyntax node = chain;
		while (IsStringConcat(model, node))
		{
			var binary = (BinaryExpressionSyntax)node;
			operands.Add(binary.Right);
			node = binary.Left;
		}
		operands.Add(node);
		operands.Reverse();
		bool hasText = false;
		bool hasHole = false;
		var result = new StringBuilder("$\"");
		foreach (ExpressionSyntax operand in operands)
		{
			switch (operand)
			{
				case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression):
					{
						string text = literal.Token.Text;
						if (!text.StartsWith("\"") || text.StartsWith("\"\"\""))
						{
							return null; // @"…" и """…""" не трогаем
						}
						result.Append(text.Substring(1, text.Length - 2).Replace("{", "{{").Replace("}", "}}"));
						hasText = true;
						break;
					}
				case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.CharacterLiteralExpression):
					{
						string inner = literal.Token.Text.Substring(1, literal.Token.Text.Length - 2);
						inner = inner == "\\'" ? "'" : inner == "\"" ? "\\\"" : inner;
						result.Append(inner.Replace("{", "{{").Replace("}", "}}"));
						hasText = true;
						break;
					}
				case InterpolatedStringExpressionSyntax interpolated:
					{
						if (!interpolated.StringStartToken.IsKind(SyntaxKind.InterpolatedStringStartToken))
						{
							return null; // $@"…"
						}
						result.Append(interpolated.Contents.ToFullString());
						hasText = true;
						break; // куски уже готовой строки (в том числе разрезанной переносом) сами поводом для склейки не служат
					}
				default:
					{
						string hole = HoleFor(model, operand);
						if (hole == null)
						{
							return null;
						}
						result.Append('{').Append(hole).Append('}');
						hasHole = true;
						break;
					}
			}
		}
		// без текста выйдет $"{a}{b}" — хуже, чем a + b; без подстановок интерполяция не нужна
		return hasText && hasHole ? result.Append('"').ToString() : null;
	}

	private static string HoleFor(SemanticModel model, ExpressionSyntax operand)
	{
		ExpressionSyntax expression = Unwrap(operand);
		string format = null;
		// value.ToString() и value.ToString("F1") у значимых типов — то же, что {value} и {value:F1}
		if (expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "ToString" } call } invocation
			&& invocation.ArgumentList.Arguments.Count <= 1)
		{
			ITypeSymbol receiverType = model.GetTypeInfo(call.Expression).Type;
			bool plainValue = receiverType != null && receiverType.IsValueType
				&& receiverType.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T;
			if (plainValue && invocation.ArgumentList.Arguments.Count == 0)
			{
				expression = Unwrap(call.Expression);
			}
			else if (plainValue && invocation.ArgumentList.Arguments[0].Expression is LiteralExpressionSyntax formatLiteral
				&& formatLiteral.IsKind(SyntaxKind.StringLiteralExpression) && formatLiteral.Token.Text.StartsWith("\"")
				&& !Regex.IsMatch(formatLiteral.Token.ValueText, "[{}\"\\\\]")
				&& receiverType.AllInterfaces.Any(i => i.Name == "IFormattable"))
			{
				expression = Unwrap(call.Expression);
				format = formatLiteral.Token.ValueText;
			}
		}
		if (expression.DescendantTokens().Any(t => t.IsKind(SyntaxKind.StringLiteralToken) && !t.Text.StartsWith("\"")))
		{
			return null; // @"…" внутри подстановки
		}
		// перенесённое на несколько строк выражение собираем в одну
		string text = Regex.Replace(expression.ToString(), @"\s*\r?\n\s*", " ");
		// двоеточие верхнего уровня (тернарный оператор, ::) читалось бы как начало формата
		bool needsParens = expression is ConditionalExpressionSyntax || expression is AssignmentExpressionSyntax
			|| expression is LambdaExpressionSyntax || expression is AliasQualifiedNameSyntax
			|| expression.DescendantNodesAndSelf(n => !(n is ParenthesizedExpressionSyntax) && !(n is ArgumentListSyntax)
				&& !(n is BracketedArgumentListSyntax)).Any(n => n is ConditionalExpressionSyntax || n is AliasQualifiedNameSyntax);
		if (needsParens)
		{
			text = "(" + text + ")";
		}
		return format == null ? text : text + ":" + format;
	}

	// ── System.Text.StringBuilder -> StringBuilder + using ───────────────────

	// Полное имя типа заменяется коротким, если короткое в этом месте ни с чем не спутать:
	// либо using уже есть, либо такого имени в области видимости нет вовсе — тогда using добавляется.
	private static void CollectQualifiedNames(SemanticModel model, SyntaxNode root, List<(int, int, string)> edits)
	{
		var compilationUnit = (CompilationUnitSyntax)root;
		var existing = new HashSet<string>(compilationUnit.Usings.Where(u => u.Alias == null && u.StaticKeyword.IsKind(SyntaxKind.None))
			.Select(u => u.Name.ToString()));
		var toAdd = new SortedSet<string>(StringComparer.Ordinal);
		var taken = new List<TextSpan>();
		foreach (SyntaxNode node in root.DescendantNodes())
		{
			if (!(node is QualifiedNameSyntax || node is MemberAccessExpressionSyntax) || InsideAny(node, taken)
				|| node.Ancestors().Any(a => a is UsingDirectiveSyntax || a is BaseNamespaceDeclarationSyntax && a.ChildNodes().First() == node
					|| a is AttributeListSyntax))
			{
				continue;
			}
			SyntaxNode left = node is QualifiedNameSyntax qualified ? qualified.Left : ((MemberAccessExpressionSyntax)node).Expression;
			SimpleNameSyntax right = node is QualifiedNameSyntax q ? q.Right : ((MemberAccessExpressionSyntax)node).Name;
			if (!(model.GetSymbolInfo(left).Symbol is INamespaceSymbol ns) || !(model.GetSymbolInfo(node).Symbol is INamedTypeSymbol type)
				|| type.ContainingType != null)
			{
				continue;
			}
			string namespaceName = ns.ToDisplayString();
			string simpleName = right.Identifier.Text;
			var visible = model.LookupNamespacesAndTypes(node.SpanStart, name: simpleName);
			bool alreadyShort = visible.Length == 1 && SymbolEqualityComparer.Default.Equals(visible[0].OriginalDefinition, type.OriginalDefinition);
			// членом класса с тем же именем (свойство Path, поле Debug…) короткое имя тоже занято
			bool shadowed = model.LookupSymbols(node.SpanStart, name: simpleName).Any(sym => !(sym is INamedTypeSymbol));
			if (shadowed || !(alreadyShort || (visible.Length == 0 && SafeToImport(namespaceName))))
			{
				continue;
			}
			if (!alreadyShort && !existing.Contains(namespaceName))
			{
				toAdd.Add(namespaceName);
			}
			edits.Add((node.SpanStart, right.SpanStart - node.SpanStart, ""));
			taken.Add(node.Span);
		}
		if (toAdd.Count > 0)
		{
			// новые using — после последнего существующего (или в начало файла)
			int at = compilationUnit.Usings.Count > 0 ? compilationUnit.Usings.Last().FullSpan.End : 0;
			string eol = root.ToFullString().Contains((char)13) ? "" + (char)13 + (char)10 : "" + (char)10;
			edits.Add((at, 0, string.Concat(toAdd.Select(name => $"using {name};{eol}"))));
		}
	}

	// Пространства имён, чьи типы не пересекаются по именам с Unity и игрой (System.Diagnostics
	// с его Debug и System с Random/Object сюда не входят).
	private static bool SafeToImport(string namespaceName)
	{
		return namespaceName is "System.Text" or "System.IO" or "System.IO.Compression" or "System.Collections.Generic"
			or "System.Collections.Concurrent" or "System.Reflection" or "System.Globalization" or "System.Net.Sockets"
			or "System.Linq" || namespaceName.StartsWith("VoxelTycoon");
	}

	// ── !(a < b) -> a >= b ───────────────────────────────────────────────────

	// Декомпилятор пишет !(a < b) там, где в IL стоит «перейти, если меньше». Для чисел это то же,
	// что a >= b; разница только при NaN (тогда !(a < b) истинно, a >= b ложно) — здесь сравниваются
	// время, цены и расстояния, NaN среди них не бывает.
	private static void CollectNegatedComparisons(SemanticModel model, SyntaxNode root, List<(int, int, string)> edits)
	{
		foreach (PrefixUnaryExpressionSyntax not in root.DescendantNodes().OfType<PrefixUnaryExpressionSyntax>())
		{
			if (!not.IsKind(SyntaxKind.LogicalNotExpression) || !(not.Operand is ParenthesizedExpressionSyntax parenthesized)
				|| !(parenthesized.Expression is BinaryExpressionSyntax comparison))
			{
				continue;
			}
			string flipped = comparison.Kind() switch
			{
				SyntaxKind.LessThanExpression => ">=",
				SyntaxKind.LessThanOrEqualExpression => ">",
				SyntaxKind.GreaterThanExpression => "<=",
				SyntaxKind.GreaterThanOrEqualExpression => "<",
				_ => null,
			};
			SyntaxNode parent = not.Parent;
			bool placeOk = parent is IfStatementSyntax || parent is WhileStatementSyntax || parent is ParenthesizedExpressionSyntax
				|| parent is ReturnStatementSyntax || parent is EqualsValueClauseSyntax || parent is ArgumentSyntax
				|| (parent is BinaryExpressionSyntax logic && (logic.IsKind(SyntaxKind.LogicalAndExpression) || logic.IsKind(SyntaxKind.LogicalOrExpression)));
			if (flipped != null && placeOk && !HasNullableOperand(model, comparison))
			{
				edits.Add((not.SpanStart, not.Span.Length, $"{comparison.Left} {flipped} {comparison.Right}"));
			}
		}
	}

	// У lifted-операторов при null «!(a < b)» истинно, а «a >= b» ложно — nullable-операнды не трогаем.
	// Неразрешённый тип — тоже не переписываем вслепую.
	private static bool HasNullableOperand(SemanticModel model, BinaryExpressionSyntax comparison)
	{
		ITypeSymbol left = model.GetTypeInfo(comparison.Left).Type;
		ITypeSymbol right = model.GetTypeInfo(comparison.Right).Type;
		return left == null || right == null
			|| left.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
			|| right.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
	}

	// ── (a != b) ? x : y -> a != b ? x : y ───────────────────────────────────

	// Скобки вокруг простого условия тернарного оператора ставит декомпилятор. Вокруг && и ||
	// оставляем: без них условие сливается с ветками.
	private static void CollectTernaryParens(SyntaxNode root, List<(int, int, string)> edits)
	{
		foreach (ConditionalExpressionSyntax conditional in root.DescendantNodes().OfType<ConditionalExpressionSyntax>())
		{
			if (!(conditional.Condition is ParenthesizedExpressionSyntax parenthesized))
			{
				continue;
			}
			ExpressionSyntax inner = parenthesized.Expression;
			bool simple = inner is IdentifierNameSyntax || inner is MemberAccessExpressionSyntax || inner is InvocationExpressionSyntax
				|| inner is ElementAccessExpressionSyntax || inner is LiteralExpressionSyntax
				|| (inner is PrefixUnaryExpressionSyntax && inner.IsKind(SyntaxKind.LogicalNotExpression))
				|| (inner is BinaryExpressionSyntax binary && (binary.IsKind(SyntaxKind.EqualsExpression)
					|| binary.IsKind(SyntaxKind.NotEqualsExpression) || binary.IsKind(SyntaxKind.LessThanExpression)
					|| binary.IsKind(SyntaxKind.LessThanOrEqualExpression) || binary.IsKind(SyntaxKind.GreaterThanExpression)
					|| binary.IsKind(SyntaxKind.GreaterThanOrEqualExpression))
					// a < b ? … после снятия скобок может разобраться как обобщённый тип a<b>
					&& !(binary.Left is IdentifierNameSyntax && binary.IsKind(SyntaxKind.LessThanExpression)));
			if (simple && !parenthesized.ToString().Contains((char)10))
			{
				edits.Add((parenthesized.OpenParenToken.SpanStart, 1, ""));
				edits.Add((parenthesized.CloseParenToken.SpanStart, 1, ""));
			}
		}
	}

	// ── 0L -> 0 ──────────────────────────────────────────────────────────────

	private static void CollectSuffixes(SemanticModel model, SyntaxNode root, List<(int, int, string)> edits)
	{
		foreach (LiteralExpressionSyntax literal in root.DescendantNodes().OfType<LiteralExpressionSyntax>())
		{
			if (!literal.IsKind(SyntaxKind.NumericLiteralExpression))
			{
				continue;
			}
			string text = literal.Token.Text;
			Match match = Regex.Match(text, @"^(\d+)([uU]?[lL]|[lL][uU]|[uU])$");
			if (!match.Success)
			{
				continue;
			}
			TypeInfo info = model.GetTypeInfo(literal);
			if (info.Type == null || info.ConvertedType == null)
			{
				continue;
			}
			// пробуем то же место с литералом без суффикса: тип после приведения и выбранный
			// метод/оператор должны остаться прежними
			var bare = SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression,
				SyntaxFactory.ParseToken(match.Groups[1].Value)).WithTriviaFrom(literal);
			// литерал — всё значение поля, константы или параметра с явно написанным типом: тип задаёт объявление
			bool wholeInitializer = literal.Parent is EqualsValueClauseSyntax equals
				&& (equals.Parent is ParameterSyntax
					|| (equals.Parent is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declared } && !declared.Type.IsVar));
			if (wholeInitializer && SymbolEqualityComparer.Default.Equals(info.ConvertedType, info.Type))
			{
				edits.Add((literal.SpanStart, literal.Span.Length, match.Groups[1].Value));
				continue;
			}
			SyntaxNode statement = literal.Ancestors().FirstOrDefault(a => a is StatementSyntax);
			if (statement == null || literal.Ancestors().Any(a => a is LambdaExpressionSyntax || a is AnonymousMethodExpressionSyntax))
			{
				continue; // поля, значения параметров по умолчанию и лямбды не проверяем — оставляем как есть
			}
			SyntaxNode newStatement = statement.ReplaceNode(literal, bare.WithAdditionalAnnotations(Marker));
			if (!model.TryGetSpeculativeSemanticModel(statement.SpanStart, (StatementSyntax)newStatement, out SemanticModel speculative))
			{
				continue;
			}
			SyntaxNode newLiteral = newStatement.GetAnnotatedNodes(Marker).First();
			TypeInfo newInfo = speculative.GetTypeInfo(newLiteral);
			if (!SymbolEqualityComparer.Default.Equals(newInfo.ConvertedType, info.ConvertedType))
			{
				continue;
			}
			// тип всех охватывающих выражений и привязка вызовов должны совпасть
			bool same = true;
			SyntaxNode oldNode = literal.Parent;
			SyntaxNode newNode = newLiteral.Parent;
			while (same && oldNode != statement && oldNode != null && newNode != null)
			{
				if (oldNode is ExpressionSyntax oldExpression && newNode is ExpressionSyntax newExpression)
				{
					TypeInfo before = model.GetTypeInfo(oldExpression);
					TypeInfo after = speculative.GetTypeInfo(newExpression);
					same = SymbolEqualityComparer.Default.Equals(before.Type, after.Type)
						&& SymbolEqualityComparer.Default.Equals(before.ConvertedType, after.ConvertedType)
						&& SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(oldExpression).Symbol,
							speculative.GetSymbolInfo(newExpression).Symbol);
				}
				oldNode = oldNode.Parent;
				newNode = newNode.Parent;
			}
			// var x = 0L и подобные: тип объявления выводится из литерала
			if (same && statement is LocalDeclarationStatementSyntax declaration && declaration.Declaration.Type.IsVar)
			{
				same = false;
			}
			if (same)
			{
				edits.Add((literal.SpanStart, literal.Span.Length, match.Groups[1].Value));
			}
		}
	}

	private static readonly SyntaxAnnotation Marker = new SyntaxAnnotation();
}
