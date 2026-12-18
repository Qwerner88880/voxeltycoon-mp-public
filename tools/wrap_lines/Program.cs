// Перенос длинных строк: основной проход вставляет только переводы строк и отступы и IL не меняет.
// Два исключения сами меняют текст (и IL): длинный строковый литерал режется на конкатенацию кусков
// «+», а комментарий в хвосте строки кода уезжает на строку выше.
//
//     dotnet run --project tools/wrap_lines -- <папка с .cs> [--limit 140] [--check]
//
// Строка длиннее лимита разбирается Roslyn-ом, и на ней ищутся группы мест, где код принято
// переносить: цепочка && / ||, тернарный оператор, склейка строк через +, аргументы вызова,
// инициализатор объекта/массива, цепочка вызовов через точку. Из групп выбирается самая внешняя,
// после переноса по которой строка укладывается в лимит (если такой нет — та, что сокращает
// сильнее всего). Получившиеся строки проходят тот же разбор ещё раз.
// Комментарии: длинный комментарий на своей строке переносится по словам, комментарий в хвосте
// строки кода уезжает на строку выше.
// --check ничего не пишет, только считает оставшиеся длинные строки.
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

internal static class Program
{
	private const int TabWidth = 4;

	private static int _limit = 140;

	// Место возможного переноса: перед токеном At. Mandatory — переносить всегда, если группа выбрана;
	// иначе перенос ставится, только когда следующий кусок не помещается в текущую строку.
	private sealed record Candidate(int At, SyntaxNode Group, int IndentDelta, bool Mandatory, bool LastResort = false);

	// Насколько «запасной» перенос (после = или после открывающей скобки вызова) хуже обычного:
	// он выбирается, только если обычный пришлось бы делать на столько уровней глубже в выражении.
	private const int LastResortPenalty = 3;

	private static int Main(string[] args)
	{
		string folder = null;
		bool check = false;
		for (int i = 0; i < args.Length; i++)
		{
			if (args[i] == "--limit")
			{
				if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out _limit))
				{
					Console.Error.WriteLine("usage: wrap_lines <folder> [--limit N] [--check]");
					return 2;
				}
				i++;
			}
			else if (args[i] == "--check")
			{
				check = true;
			}
			else
			{
				folder = args[i];
			}
		}
		if (folder == null)
		{
			Console.Error.WriteLine("usage: wrap_lines <folder> [--limit N] [--check]");
			return 2;
		}
		int filesChanged = 0;
		int longBefore = 0;
		int longAfter = 0;
		foreach (string path in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
		{
			string relative = Path.GetRelativePath(folder, path);
			if (relative.StartsWith("obj" + Path.DirectorySeparatorChar) || relative.StartsWith("bin" + Path.DirectorySeparatorChar))
			{
				continue;
			}
			byte[] raw = File.ReadAllBytes(path);
			bool bom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
			string original;
			try
			{
				original = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(raw, bom ? 3 : 0, raw.Length - (bom ? 3 : 0));
			}
			catch (DecoderFallbackException)
			{
				// не-UTF8 (например, CP1251): молчаливая перезапись заменила бы текст на U+FFFD
				Console.WriteLine($"skipped (not UTF-8): {relative}");
				continue;
			}
			longBefore += CountLong(original);
			string text = original;
			// код -> строки -> снова код: разрезанная строка становится цепочкой «+», которую переносит код
			bool splitStrings = !relative.EndsWith("MpStrings.cs");
			for (int round = 0; round < 6; round++)
			{
				string before = text;
				for (int pass = 0; pass < 12; pass++)
				{
					string next = WrapCodePass(text);
					if (next == text)
					{
						break;
					}
					text = next;
				}
				if (splitStrings)
				{
					text = SplitStringsPass(text);
				}
				if (text == before)
				{
					break;
				}
			}
			for (int pass = 0; pass < 4; pass++)
			{
				string next = WrapCommentsPass(text);
				if (next == text)
				{
					break;
				}
				text = next;
			}
			longAfter += CountLong(text);
			if (text != original)
			{
				filesChanged++;
				if (!check)
				{
					byte[] body = new UTF8Encoding(false).GetBytes(text);
					using FileStream stream = File.Create(path);
					if (bom)
					{
						stream.Write(new byte[] { 0xEF, 0xBB, 0xBF });
					}
					stream.Write(body);
				}
			}
		}
		Console.WriteLine($"limit={_limit}: long lines {longBefore} -> {longAfter}, files changed: {filesChanged}{(check ? " (check only)" : "")}");
		return 0;
	}

	private static int Width(string s)
	{
		int width = 0;
		foreach (char c in s)
		{
			width += c == '\t' ? TabWidth : 1;
		}
		return width;
	}

	private static int CountLong(string text)
	{
		int count = 0;
		foreach (string line in text.Split('\n'))
		{
			if (Width(line.TrimEnd('\r')) > _limit)
			{
				count++;
			}
		}
		return count;
	}

	private static SyntaxNode Parse(string text)
	{
		return CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.CSharp11)).GetRoot();
	}

	private static string Indent(string line)
	{
		int i = 0;
		while (i < line.Length && (line[i] == '\t' || line[i] == ' '))
		{
			i++;
		}
		return line.Substring(0, i);
	}

	// ── перенос кода ─────────────────────────────────────────────────────────

	private static string WrapCodePass(string text)
	{
		SyntaxNode root = Parse(text);
		SourceText source = root.SyntaxTree.GetText();
		List<Candidate> candidates = CollectCandidates(root);
		if (candidates.Count == 0)
		{
			return text;
		}
		// у последней строки без перевода EOL неизвестен: берём как в остальном файле, чтобы не занести CRLF в LF-файл
		string missingEol = text.Contains("\r\n") ? "\r\n" : "\n";
		var byLine = new Dictionary<int, List<Candidate>>();
		foreach (Candidate candidate in candidates)
		{
			int lineNumber = source.Lines.GetLineFromPosition(candidate.At).LineNumber;
			if (!byLine.TryGetValue(lineNumber, out List<Candidate> list))
			{
				byLine[lineNumber] = list = new List<Candidate>();
			}
			list.Add(candidate);
		}
		var builder = new StringBuilder(text.Length + 1024);
		foreach (TextLine line in source.Lines)
		{
			string lineText = source.ToString(line.Span);
			string eol = source.ToString(TextSpan.FromBounds(line.End, line.EndIncludingLineBreak));
			string replaced = null;
			if (Width(lineText) > _limit && byLine.TryGetValue(line.LineNumber, out List<Candidate> onLine))
			{
				replaced = WrapLine(lineText, line.Start, onLine, eol.Length == 0 ? missingEol : eol);
			}
			builder.Append(replaced ?? lineText).Append(eol);
		}
		return builder.ToString();
	}

	private static string WrapLine(string lineText, int lineStart, List<Candidate> onLine, string eol)
	{
		// сначала — только внешние группы; если ни одна не помогла, разрешаем и вложенные
		return ChooseWrap(lineText, lineStart, onLine, eol, outerFirst: true)
			?? ChooseWrap(lineText, lineStart, onLine, eol, outerFirst: false);
	}

	private static string ChooseWrap(string lineText, int lineStart, List<Candidate> onLine, string eol, bool outerFirst)
	{
		string indent = Indent(lineText);
		int originalWidth = Width(lineText);
		// (результат, ширина самой длинной строки, глубина группы в дереве)
		var options = new List<(string Text, int MaxWidth, int Depth)>();
		var groupsOnLine = new HashSet<SyntaxNode>(onLine.Where(c => c.At - lineStart > indent.Length).Select(c => c.Group));
		foreach (IGrouping<SyntaxNode, Candidate> group in onLine.GroupBy(c => c.Group))
		{
			if (outerFirst && InsideUnbrokenExpression(group.Key, groupsOnLine))
			{
				continue;
			}
			List<Candidate> points = group.Where(c => c.At - lineStart > indent.Length).OrderBy(c => c.At).ToList();
			if (points.Count == 0)
			{
				continue;
			}
			string result = ApplyGroup(lineText, lineStart, points, indent, eol, out int maxWidth);
			if (result != null && maxWidth < originalWidth)
			{
				options.Add((result, maxWidth, group.Key.Ancestors().Count() + (points[0].LastResort ? LastResortPenalty : 0)));
			}
		}
		if (options.Count == 0)
		{
			return null;
		}
		// 1) самая внешняя группа, после которой всё помещается; 2) самая внешняя, заметно сокращающая
		// строку (остальное доделает следующий проход); 3) та, что сокращает сильнее всего
		var fitting = options.Where(o => o.MaxWidth <= _limit).OrderBy(o => o.Depth).ToList();
		if (fitting.Count > 0)
		{
			return fitting[0].Text;
		}
		var helpful = options.Where(o => o.MaxWidth <= originalWidth * 85 / 100).OrderBy(o => o.Depth).ToList();
		if (helpful.Count > 0)
		{
			return helpful[0].Text;
		}
		return options.OrderBy(o => o.MaxWidth).ThenBy(o => o.Depth).First().Text;
	}

	// Группа лежит внутри условия, тернарного оператора или склейки, которые на этой строке ещё не
	// перенесены. Переносить сначала внутреннее нельзя: «a || b» + перенос + «&& c» читается неверно,
	// а аргумент, разорванный посреди условия, прячет само условие.
	private static bool InsideUnbrokenExpression(SyntaxNode group, HashSet<SyntaxNode> groupsOnLine)
	{
		foreach (SyntaxNode ancestor in group.Ancestors())
		{
			if (ancestor is StatementSyntax || ancestor is MemberDeclarationSyntax || ancestor is LambdaExpressionSyntax)
			{
				return false;
			}
			bool blocking = ancestor is ConditionalExpressionSyntax
				|| (ancestor is BinaryExpressionSyntax binary && IsChainKind(binary.Kind()));
			if (blocking && groupsOnLine.Contains(ancestor))
			{
				return true;
			}
		}
		return false;
	}

	private static bool IsLogical(SyntaxNode node)
	{
		return node != null && (node.IsKind(SyntaxKind.LogicalAndExpression) || node.IsKind(SyntaxKind.LogicalOrExpression));
	}

	private static string ApplyGroup(string lineText, int lineStart, List<Candidate> points, string indent, string eol, out int maxWidth)
	{
		string head = lineText.Substring(0, points[0].At - lineStart);
		var pieces = new List<string>();
		for (int i = 0; i < points.Count; i++)
		{
			int from = points[i].At - lineStart;
			int to = i + 1 < points.Count ? points[i + 1].At - lineStart : lineText.Length;
			pieces.Add(lineText.Substring(from, to - from));
		}
		// жадная раскладка: необязательный перенос ставится, когда следующий кусок не помещается
		var breaks = new bool[points.Count];
		string current = head;
		for (int i = 0; i < points.Count; i++)
		{
			breaks[i] = points[i].Mandatory || Width(current) + Width(pieces[i].TrimEnd()) > _limit;
			current = breaks[i] ? indent + new string('	', points[i].IndentDelta) + pieces[i] : current + pieces[i];
		}
		if (!breaks.Any(b => b))
		{
			maxWidth = 0;
			return null;
		}
		// один перенос с коротким «хвостом» на второй строке — ищем более ровное деление
		if (breaks.Count(b => b) == 1 && !points.Any(p => p.Mandatory) && Width(current.Trim()) < _limit / 4)
		{
			int bestAt = Array.IndexOf(breaks, true);
			Render(head, pieces, points, breaks, indent, eol, out int bestWidth);
			for (int i = 0; i < points.Count; i++)
			{
				var attempt = new bool[points.Count];
				attempt[i] = true;
				Render(head, pieces, points, attempt, indent, eol, out int width);
				if (width < bestWidth)
				{
					bestWidth = width;
					bestAt = i;
				}
			}
			breaks = new bool[points.Count];
			breaks[bestAt] = true;
		}
		return Render(head, pieces, points, breaks, indent, eol, out maxWidth);
	}

	private static string Render(string head, List<string> pieces, List<Candidate> points, bool[] breaks, string indent, string eol, out int maxWidth)
	{
		maxWidth = 0;
		var result = new StringBuilder();
		string current = head;
		for (int i = 0; i < points.Count; i++)
		{
			if (breaks[i])
			{
				string finished = current.TrimEnd();
				maxWidth = Math.Max(maxWidth, Width(finished));
				result.Append(finished).Append(eol);
				current = indent + new string('	', points[i].IndentDelta) + pieces[i];
			}
			else
			{
				current += pieces[i];
			}
		}
		maxWidth = Math.Max(maxWidth, Width(current));
		return result.Append(current).ToString();
	}

	private static List<Candidate> CollectCandidates(SyntaxNode root)
	{
		var candidates = new List<Candidate>();
		foreach (SyntaxNode node in root.DescendantNodes())
		{
			switch (node)
			{
				case BinaryExpressionSyntax binary when IsChainKind(binary.Kind()):
					{
						if (Excluded(binary))
						{
							break;
						}
						SyntaxNode chain = ChainRoot(binary);
						bool logical = binary.IsKind(SyntaxKind.LogicalAndExpression) || binary.IsKind(SyntaxKind.LogicalOrExpression);
						if (binary.IsKind(SyntaxKind.AddExpression))
						{
							// "подпись=" + значение держим вместе: после строкового куска перенос только перед другим строковым
							ExpressionSyntax before = binary.Left is BinaryExpressionSyntax left && left.IsKind(SyntaxKind.AddExpression)
								? left.Right
								: binary.Left;
							if (IsStringPiece(before) && !IsStringPiece(binary.Right))
							{
								break;
							}
						}
						candidates.Add(new Candidate(binary.OperatorToken.SpanStart, chain, 1, logical));
						break;
					}
				case ConditionalExpressionSyntax conditional:
					if (!Excluded(conditional))
					{
						candidates.Add(new Candidate(conditional.QuestionToken.SpanStart, conditional, 1, true));
						candidates.Add(new Candidate(conditional.ColonToken.SpanStart, conditional, 1, true));
					}
					break;
				case ArrowExpressionClauseSyntax arrow when arrow.Parent is MemberDeclarationSyntax || arrow.Parent is AccessorDeclarationSyntax:
					candidates.Add(new Candidate(arrow.Expression.SpanStart, arrow, 1, true));
					break;
				case EqualsValueClauseSyntax equals when equals.Parent is VariableDeclaratorSyntax:
					candidates.Add(new Candidate(equals.Value.SpanStart, equals, 1, true, LastResort: true));
					break;
				case AssignmentExpressionSyntax assignment
					when assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) && assignment.Parent is ExpressionStatementSyntax:
					candidates.Add(new Candidate(assignment.Right.SpanStart, assignment, 1, true, LastResort: true));
					break;
				case ArgumentListSyntax arguments:
					AddListCandidates(candidates, arguments, arguments.Arguments);
					if (arguments.Arguments.Count > 0 && arguments.Parent is InvocationExpressionSyntax && !Excluded(arguments))
					{
						// вызов( / аргументы) — отдельная группа с ключом «первый аргумент»
						candidates.Add(new Candidate(arguments.Arguments[0].SpanStart, arguments.Arguments[0], 1, true, LastResort: true));
					}
					break;
				case ParameterListSyntax parameters when !(parameters.Parent is LambdaExpressionSyntax):
					AddListCandidates(candidates, parameters, parameters.Parameters);
					break;
				case BaseListSyntax bases:
					AddListCandidates(candidates, bases, bases.Types);
					break;
				case InitializerExpressionSyntax initializer:
					AddInitializerCandidates(candidates, initializer);
					break;
				case MemberAccessExpressionSyntax access
					when access.Expression is InvocationExpressionSyntax && access.Parent is InvocationExpressionSyntax:
					if (!Excluded(access))
					{
						candidates.Add(new Candidate(access.OperatorToken.SpanStart, FluentRoot(access), 1, false));
					}
					break;
			}
		}
		return candidates;
	}

	private static bool IsChainKind(SyntaxKind kind)
	{
		return kind == SyntaxKind.LogicalAndExpression || kind == SyntaxKind.LogicalOrExpression
			|| kind == SyntaxKind.AddExpression || kind == SyntaxKind.CoalesceExpression
			|| kind == SyntaxKind.BitwiseOrExpression || kind == SyntaxKind.ExclusiveOrExpression;
	}

	private static SyntaxNode ChainRoot(BinaryExpressionSyntax binary)
	{
		SyntaxNode node = binary;
		while (node.Parent is BinaryExpressionSyntax parent && parent.Kind() == binary.Kind() && parent.Left == node)
		{
			node = parent;
		}
		return node;
	}

	private static SyntaxNode FluentRoot(MemberAccessExpressionSyntax access)
	{
		SyntaxNode node = access.Parent;
		while (node.Parent is MemberAccessExpressionSyntax parent && parent.Expression == node && parent.Parent is InvocationExpressionSyntax)
		{
			node = parent.Parent;
		}
		return node;
	}

	private static bool IsStringPiece(ExpressionSyntax expression)
	{
		return expression.IsKind(SyntaxKind.StringLiteralExpression) || expression is InterpolatedStringExpressionSyntax;
	}

	// Внутри подстановки $"{…}" и в атрибутах не переносим.
	private static bool Excluded(SyntaxNode node)
	{
		foreach (SyntaxNode ancestor in node.Ancestors())
		{
			if (ancestor is InterpolationSyntax || ancestor is AttributeListSyntax)
			{
				return true;
			}
			if (ancestor is StatementSyntax || ancestor is MemberDeclarationSyntax)
			{
				return false;
			}
		}
		return false;
	}

	private static void AddListCandidates<T>(List<Candidate> candidates, SyntaxNode list, SeparatedSyntaxList<T> items) where T : SyntaxNode
	{
		if (items.Count < 2 || Excluded(list))
		{
			return;
		}
		for (int i = 1; i < items.Count; i++)
		{
			candidates.Add(new Candidate(items[i].SpanStart, list, 1, false));
		}
	}

	private static void AddInitializerCandidates(List<Candidate> candidates, InitializerExpressionSyntax initializer)
	{
		bool isObject = initializer.IsKind(SyntaxKind.ObjectInitializerExpression);
		bool isList = initializer.IsKind(SyntaxKind.CollectionInitializerExpression) || initializer.IsKind(SyntaxKind.ArrayInitializerExpression);
		if ((!isObject && !isList) || initializer.Expressions.Count == 0 || Excluded(initializer))
		{
			return;
		}
		FileLinePositionSpan span = initializer.GetLocation().GetLineSpan();
		if (span.StartLinePosition.Line != span.EndLinePosition.Line)
		{
			// уже разнесён по строкам: длинную строку элементов дорезаем с тем же отступом
			if (isList)
			{
				foreach (ExpressionSyntax element in initializer.Expressions)
				{
					candidates.Add(new Candidate(element.SpanStart, initializer, 0, false));
				}
			}
			return;
		}
		candidates.Add(new Candidate(initializer.OpenBraceToken.SpanStart, initializer, 0, true));
		for (int i = 0; i < initializer.Expressions.Count; i++)
		{
			candidates.Add(new Candidate(initializer.Expressions[i].SpanStart, initializer, 1, isObject || i == 0));
		}
		candidates.Add(new Candidate(initializer.CloseBraceToken.SpanStart, initializer, 0, true));
	}

	// ── длинные строковые литералы ───────────────────────────────────────────

	// Строка, из-за которой не помещается строка кода, режется по пробелам на куски, склеенные «+»:
	// "aaa bbb" -> "aaa " + "bbb",  $"a {x} b {y}" -> $"a {x} " + $"b {y}". Подстановки {…} не рвутся.
	private static string SplitStringsPass(string text)
	{
		SyntaxNode root = Parse(text);
		SourceText source = root.SyntaxTree.GetText();
		var edits = new List<(TextSpan Span, string Text)>();
		var doneLines = new HashSet<int>();
		foreach (SyntaxNode node in root.DescendantNodes())
		{
			bool literal = node is LiteralExpressionSyntax plain && plain.IsKind(SyntaxKind.StringLiteralExpression)
				&& plain.Token.Text.StartsWith("\"") && !plain.Token.Text.StartsWith("\"\"\"");
			bool interpolated = node is InterpolatedStringExpressionSyntax interp
				&& interp.StringStartToken.IsKind(SyntaxKind.InterpolatedStringStartToken);
			if (!literal && !interpolated)
			{
				continue;
			}
			TextLine line = source.Lines.GetLineFromPosition(node.SpanStart);
			string lineText = source.ToString(line.Span);
			if (node.Span.End > line.End || Width(lineText) <= _limit || doneLines.Contains(line.LineNumber) || !SplitAllowed(node))
			{
				continue;
			}
			string indent = Indent(lineText);
			int startColumn = Width(lineText.Substring(0, node.SpanStart - line.Start));
			int nextBudget = _limit - Width(indent) - 12;
			int firstBudget = _limit - startColumn - 3;
			if (firstBudget < 25)
			{
				firstBudget = nextBudget; // строку сначала унесёт на свою строку перенос кода
			}
			string replacement = SplitString(node, firstBudget, nextBudget);
			if (replacement != null)
			{
				edits.Add((node.Span, replacement));
				doneLines.Add(line.LineNumber);
			}
		}
		if (edits.Count == 0)
		{
			return text;
		}
		var builder = new StringBuilder(text);
		foreach ((TextSpan span, string replacement) in edits.OrderByDescending(e => e.Span.Start))
		{
			builder.Remove(span.Start, span.Length).Insert(span.Start, replacement);
		}
		return builder.ToString();
	}

	// Резать можно только там, где «a» + «b» значит то же, что целая строка, и не обязана быть константой.
	private static bool SplitAllowed(SyntaxNode node)
	{
		SyntaxNode parent = node.Parent;
		bool placeOk = parent is ArgumentSyntax || parent is ReturnStatementSyntax || parent is ParenthesizedExpressionSyntax
			|| parent is ArrowExpressionClauseSyntax || parent is ThrowStatementSyntax || parent is ConditionalExpressionSyntax
			|| (parent is EqualsValueClauseSyntax && !(parent.Parent is ParameterSyntax))
			|| (parent is AssignmentExpressionSyntax assignment && assignment.Right == node)
			|| (parent is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.AddExpression))
			|| (parent is LambdaExpressionSyntax);
		if (!placeOk)
		{
			return false;
		}
		foreach (SyntaxNode ancestor in node.Ancestors())
		{
			if (ancestor is AttributeSyntax || ancestor is InterpolationSyntax || ancestor is CaseSwitchLabelSyntax
				|| ancestor is ParameterSyntax)
			{
				return false;
			}
			if (ancestor is FieldDeclarationSyntax field && field.Modifiers.Any(SyntaxKind.ConstKeyword))
			{
				return false;
			}
			if (ancestor is LocalDeclarationStatementSyntax local && local.IsConst)
			{
				return false;
			}
		}
		return true;
	}

	private static string SplitString(SyntaxNode node, int firstBudget, int nextBudget)
	{
		// единицы: слово с пробелами после него либо подстановка целиком
		var units = new List<(string Text, bool Hole)>();
		bool interpolated = node is InterpolatedStringExpressionSyntax;
		if (node is InterpolatedStringExpressionSyntax interp)
		{
			foreach (InterpolatedStringContentSyntax content in interp.Contents)
			{
				if (content is InterpolatedStringTextSyntax textPart)
				{
					AddWords(units, textPart.TextToken.Text);
				}
				else
				{
					units.Add((content.ToString(), true));
				}
			}
		}
		else
		{
			string raw = ((LiteralExpressionSyntax)node).Token.Text;
			AddWords(units, raw.Substring(1, raw.Length - 2));
		}
		// резать можно только после пробела, поэтому слово и прилипшие к нему подстановки — один блок
		var blocks = new List<(string Text, bool Hole)>();
		var pendingText = new StringBuilder();
		bool pendingHole = false;
		foreach ((string Text, bool Hole) unit in units)
		{
			pendingText.Append(unit.Text);
			pendingHole |= unit.Hole;
			// в строке без пробелов (ключ вида a|b|c) блок закрывается на разделителе между подстановками
			if (!unit.Hole && (unit.Text.EndsWith(" ") || pendingText.Length >= 70))
			{
				blocks.Add((pendingText.ToString(), pendingHole));
				pendingText.Clear();
				pendingHole = false;
			}
		}
		if (pendingText.Length > 0)
		{
			blocks.Add((pendingText.ToString(), pendingHole));
		}
		units = blocks;
		List<List<(string Text, bool Hole)>> pieces = Distribute(units, firstBudget, nextBudget);
		if (pieces.Count < 2)
		{
			return null;
		}
		// короткий «хвост» в последнем куске — делим ровнее: тот же счёт кусков, но под среднюю длину
		int lastLength = pieces[pieces.Count - 1].Sum(u => u.Text.Length);
		if (lastLength < 30)
		{
			int target = units.Sum(u => u.Text.Length) / pieces.Count + 12;
			List<List<(string Text, bool Hole)>> even = Distribute(units, Math.Min(firstBudget, target), Math.Min(nextBudget, target));
			if (even.Count == pieces.Count)
			{
				pieces = even;
			}
		}
		var result = new StringBuilder();
		for (int i = 0; i < pieces.Count; i++)
		{
			string body = string.Concat(pieces[i].Select(u => u.Text));
			bool hasHole = pieces[i].Any(u => u.Hole);
			if (i > 0)
			{
				result.Append(" + ");
			}
			if (interpolated && hasHole)
			{
				result.Append("$\"").Append(body).Append('"');
			}
			else
			{
				// кусок без подстановок — обычная строка: удвоенные скобки интерполяции возвращаем
				result.Append('"').Append(interpolated ? body.Replace("{{", "{").Replace("}}", "}") : body).Append('"');
			}
		}
		return result.ToString();
	}

	private static List<List<(string Text, bool Hole)>> Distribute(List<(string Text, bool Hole)> units, int firstBudget, int nextBudget)
	{
		var pieces = new List<List<(string Text, bool Hole)>> { new List<(string, bool)>() };
		int used = 0;
		int budget = firstBudget;
		foreach ((string Text, bool Hole) unit in units)
		{
			List<(string Text, bool Hole)> current = pieces[pieces.Count - 1];
			bool canBreakHere = current.Count > 0;
			if (used + unit.Text.Length > budget && canBreakHere)
			{
				pieces.Add(new List<(string, bool)>());
				used = 0;
				budget = nextBudget;
			}
			pieces[pieces.Count - 1].Add(unit);
			used += unit.Text.Length;
		}
		return pieces;
	}

	private static void AddWords(List<(string Text, bool Hole)> units, string raw)
	{
		int start = 0;
		for (int i = 0; i < raw.Length; i++)
		{
			if (raw[i] == ' ' && (i + 1 == raw.Length || raw[i + 1] != ' '))
			{
				units.Add((raw.Substring(start, i + 1 - start), false));
				start = i + 1;
			}
		}
		if (start < raw.Length)
		{
			units.Add((raw.Substring(start), false));
		}
	}

	// ── перенос комментариев ─────────────────────────────────────────────────

	private static string WrapCommentsPass(string text)
	{
		SyntaxNode root = Parse(text);
		SourceText source = root.SyntaxTree.GetText();
		// у последней строки без перевода EOL неизвестен: берём как в остальном файле (см. WrapCodePass)
		string missingEol = text.Contains("\r\n") ? "\r\n" : "\n";
		var builder = new StringBuilder(text.Length + 1024);
		foreach (TextLine line in source.Lines)
		{
			string lineText = source.ToString(line.Span);
			string eol = source.ToString(TextSpan.FromBounds(line.End, line.EndIncludingLineBreak));
			string replaced = null;
			if (Width(lineText) > _limit)
			{
				replaced = WrapCommentLine(root, lineText, line, eol.Length == 0 ? missingEol : eol);
			}
			builder.Append(replaced ?? lineText).Append(eol);
		}
		return builder.ToString();
	}

	private static string WrapCommentLine(SyntaxNode root, string lineText, TextLine line, string eol)
	{
		string indent = Indent(lineText);
		string body = lineText.Substring(indent.Length);
		if (body.StartsWith("//"))
		{
			// строка целиком — комментарий (обычный или ///); убеждаемся, что это не середина строкового литерала
			SyntaxTrivia trivia = root.FindTrivia(line.Start + indent.Length, findInsideTrivia: false);
			if (!trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) && !trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia))
			{
				return null;
			}
			string marker = body.StartsWith("///") ? "///" : "//";
			return WrapWords(indent + marker + " ", body.Substring(marker.Length).TrimStart(), eol);
		}
		// комментарий в хвосте строки кода — на строку выше
		SyntaxTrivia tail = root.FindTrivia(line.End - 1, findInsideTrivia: false);
		if (!tail.IsKind(SyntaxKind.SingleLineCommentTrivia) || tail.SpanStart <= line.Start + indent.Length)
		{
			return null;
		}
		string code = lineText.Substring(0, tail.SpanStart - line.Start).TrimEnd();
		if (Width(code) > _limit)
		{
			return null; // сначала должен уложиться сам код
		}
		string comment = tail.ToString();
		string wrapped = WrapWords(indent + "// ", comment.Substring(2).TrimStart(), eol) ?? indent + comment;
		return wrapped + eol + code;
	}

	private static string WrapWords(string prefix, string content, string eol)
	{
		string[] words = content.Split(' ');
		var result = new StringBuilder();
		string current = prefix;
		bool lineHasWord = false;
		int lines = 1;
		foreach (string word in words)
		{
			if (lineHasWord && Width(current) + 1 + word.Length > _limit)
			{
				result.Append(current).Append(eol);
				current = prefix + word;
				lines++;
			}
			else
			{
				current += (lineHasWord ? " " : "") + word;
			}
			lineHasWord = true;
		}
		result.Append(current);
		return lines > 1 ? result.ToString() : null;
	}
}
