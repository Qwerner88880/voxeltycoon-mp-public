// Модель API игры: снимок только тех типов, от которых зависит мод. Один и тот же снимок строится из
// папки Managed и читается из файла, поэтому сравнение работает и после обновления Steam.
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

internal static class Names
{
	/// <summary>Имя типа, одинаковое для определения и ссылки: параметры обобщений — по номеру.</summary>
	public static string Of(TypeReference type)
	{
		switch (type)
		{
			case null:
				return "";
			case GenericParameter parameter:
				return (parameter.Type == GenericParameterType.Method ? "!!" : "!") + parameter.Position;
			case GenericInstanceType generic:
				return Of(generic.ElementType) + "<" + string.Join(",", generic.GenericArguments.Select(Of)) + ">";
			case ArrayType array:
				return Of(array.ElementType) + "[" + new string(',', array.Rank - 1) + "]";
			case ByReferenceType byReference:
				return Of(byReference.ElementType) + "&";
			case PointerType pointer:
				return Of(pointer.ElementType) + "*";
			case TypeSpecification specification:
				return Of(specification.ElementType);
			default:
				return Stable(type.FullName);
		}
	}

	/// <summary>Счётчики в именах, которые придумал компилятор, меняются без изменения кода.</summary>
	public static string Stable(string name)
	{
		if (name.IndexOf('<') < 0)
		{
			return name;
		}
		if (name.StartsWith("<PrivateImplementationDetails>"))
		{
			return "<PrivateImplementationDetails>";
		}
		return Regex.Replace(name, @"(?<=__|DisplayClass)\d+(_\d+)*", "#");
	}
}

internal sealed class GameType
{
	public string Name;
	public string Base = "";
	public string Kind = "";
	public List<GameMethod> Methods = new();
	public Dictionary<string, GameField> Fields = new();
}

internal sealed class GameMethod
{
	public string Name;
	public string[] Types = Array.Empty<string>();
	public string[] Params = Array.Empty<string>();
	public string Return = "";
	public string Modifiers = "";
	public string Hash = "";
	public string[] Calls = Array.Empty<string>();

	// GetAll() и GetAll<T>() — разные методы с одинаковыми параметрами
	public int Arity;

	public bool IsStatic => Modifiers.Split(' ').Contains("static");

	public string Key => Name + (Arity > 0 ? "`" + Arity : "") + "(" + string.Join(", ", Types) + ")" + (Name is "op_Implicit" or "op_Explicit" ? ":" + Return : "");

	public string Signature => (Modifiers.Length > 0 ? Modifiers + " " : "") + Return + " " + Name + (Arity > 0 ? "`" + Arity : "") + "("
		+ string.Join(", ", Types.Zip(Params, (t, n) => t + " " + n)) + ")";
}

internal sealed class GameField
{
	public string Name;
	public string Type = "";
	public string Modifiers = "";
	public string Const = "";
}

/// <summary>Все типы из библиотек одной папки Managed.</summary>
internal sealed class GameAssemblies
{
	public readonly Dictionary<string, TypeDefinition> Types = new();
	public readonly HashSet<string> Assemblies = new();
	private ILookup<string, TypeDefinition> _derived;

	private static readonly string[] Framework = { "System", "mscorlib", "netstandard", "Mono.", "Microsoft." };

	public GameAssemblies(IEnumerable<ModuleDefinition> modules)
	{
		foreach (var module in modules)
		{
			Assemblies.Add(module.Assembly.Name.Name);
			foreach (var type in module.GetTypes())
			{
				Types.TryAdd(Names.Of(type), type);
			}
		}
	}

	public static GameAssemblies Load(string folder)
	{
		if (!File.Exists(Path.Combine(folder, "VoxelTycoon.dll")))
		{
			throw new FileNotFoundException("в папке нет VoxelTycoon.dll: " + folder);
		}
		var modules = new List<ModuleDefinition>();
		// Сначала сама игра: при совпадении имён типов нужен её тип
		foreach (var file in Directory.GetFiles(folder, "*.dll")
			.OrderBy(f => Path.GetFileName(f).StartsWith("VoxelTycoon") ? 0 : 1).ThenBy(f => f, StringComparer.Ordinal))
		{
			if (Framework.Any(p => Path.GetFileName(file).StartsWith(p)))
			{
				continue;
			}
			try
			{
				modules.Add(ModuleDefinition.ReadModule(file));
			}
			catch (BadImageFormatException)
			{
				// нативная библиотека рядом с управляемыми — не часть API
			}
		}
		return new GameAssemblies(modules);
	}

	public IEnumerable<TypeDefinition> Derived(string name)
	{
		_derived ??= Types.Values.Where(t => t.BaseType != null).ToLookup(t => Names.Of(t.BaseType.GetElementType()));
		foreach (var type in _derived[name])
		{
			yield return type;
			foreach (var deeper in Derived(Names.Of(type)))
			{
				yield return deeper;
			}
		}
	}

	public Snapshot Take(IEnumerable<string> typeNames)
	{
		var snapshot = new Snapshot();
		snapshot.Assemblies.UnionWith(Assemblies);
		var queue = new Queue<string>(typeNames);
		while (queue.Count > 0)
		{
			var name = queue.Dequeue();
			if (snapshot.Types.ContainsKey(name) || !Types.TryGetValue(name, out var definition))
			{
				continue;
			}
			var type = Describe(definition);
			snapshot.Types.Add(name, type);
			if (type.Base.Length > 0)
			{
				queue.Enqueue(type.Base);
			}
		}
		return snapshot;
	}

	private static GameType Describe(TypeDefinition definition)
	{
		var type = new GameType
		{
			Name = Names.Of(definition),
			Base = definition.BaseType == null ? "" : Names.Of(definition.BaseType.GetElementType()),
			Kind = definition.IsEnum ? "enum" : definition.IsInterface ? "interface" : definition.IsValueType ? "struct" : "class"
		};
		foreach (var field in definition.Fields)
		{
			var constant = "";
			if (field.HasConstant)
			{
				var text = Convert.ToString(field.Constant, System.Globalization.CultureInfo.InvariantCulture) ?? "null";
				// в снимке, который лежит в репозитории, строк игры нет — только хэши
				constant = field.Constant is string ? "str:" + Body.Short(text) : text;
			}
			type.Fields[Names.Stable(field.Name)] = new GameField
			{
				Name = Names.Stable(field.Name),
				Type = Names.Of(field.FieldType),
				Modifiers = field.IsStatic ? "static" : "",
				Const = constant
			};
		}
		foreach (var method in definition.Methods)
		{
			// лямбды и прочий код компилятора входит в хэш метода, который его создал
			if (method.Name.StartsWith("<"))
			{
				continue;
			}
			var (hash, calls) = Body.Hash(method);
			type.Methods.Add(new GameMethod
			{
				Name = method.Name,
				Arity = method.GenericParameters.Count,
				Types = method.Parameters.Select(p => Names.Of(p.ParameterType)).ToArray(),
				Params = method.Parameters.Select(p => p.Name).ToArray(),
				Return = Names.Of(method.ReturnType),
				Modifiers = ((method.IsStatic ? "static " : "") + (method.IsVirtual && !method.IsFinal ? "virtual" : "")).Trim(),
				Hash = hash,
				Calls = calls
			});
		}
		return type;
	}
}

internal static class Body
{
	public static string Short(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 8);

	/// <summary>Хэш IL без смещений, токенов и счётчиков компилятора, и список вызываемых методов.</summary>
	public static (string hash, string[] calls) Hash(MethodDefinition method)
	{
		if (!method.HasBody)
		{
			return ("", Array.Empty<string>());
		}
		var text = new StringBuilder();
		var calls = new SortedSet<string>(StringComparer.Ordinal);
		var seen = new HashSet<MethodDefinition> { method };
		var queue = new Queue<MethodDefinition>();
		queue.Enqueue(method);

		void Follow(IEnumerable<MethodDefinition> methods)
		{
			foreach (var next in methods)
			{
				if (next.HasBody && seen.Add(next))
				{
					queue.Enqueue(next);
				}
			}
		}

		// Итераторы и async: код метода лежит в отдельном классе компилятора
		void FollowStateMachine(TypeReference type)
		{
			if (type is GenericInstanceType generic)
			{
				type = generic.ElementType;
			}
			if (type is TypeDefinition definition && definition.Name.StartsWith("<") && definition.Name.Contains(">d"))
			{
				Follow(definition.Methods);
			}
		}

		while (queue.Count > 0)
		{
			var current = queue.Dequeue();
			var body = current.Body;
			body.SimplifyMacros();
			var instructions = body.Instructions.Where(i => i.OpCode.Code != Code.Nop).ToList();
			var index = new Dictionary<Instruction, int>();
			for (var i = 0; i < instructions.Count; i++)
			{
				index[instructions[i]] = i;
			}
			int At(Instruction target)
			{
				while (target != null && !index.ContainsKey(target))
				{
					target = target.Next;
				}
				return target == null ? -1 : index[target];
			}
			foreach (var instruction in instructions)
			{
				text.Append(instruction.OpCode.Name).Append(' ');
				switch (instruction.Operand)
				{
					case MethodReference called:
						var name = Names.Of(called.DeclaringType) + "::" + Names.Stable(called.Name);
						text.Append(name).Append('(').AppendJoin(",", called.Parameters.Select(p => Names.Of(p.ParameterType))).Append(')');
						if (called is GenericInstanceMethod generic)
						{
							text.Append('<').AppendJoin(",", generic.GenericArguments.Select(Names.Of)).Append('>');
							foreach (var argument in generic.GenericArguments)
							{
								FollowStateMachine(argument);
							}
						}
						var target = called.GetElementMethod() as MethodDefinition;
						if (target != null && target.Name.StartsWith("<"))
						{
							Follow(new[] { target });
						}
						else if (!called.Name.StartsWith("<") && !called.DeclaringType.Name.StartsWith("<"))
						{
							calls.Add(Names.Of(called.DeclaringType.GetElementType()) + "::" + called.Name);
						}
						FollowStateMachine(called.DeclaringType);
						break;
					case FieldReference field:
						text.Append(Names.Of(field.DeclaringType)).Append("::");
						// имя поля в служебном классе компилятора — хэш содержимого
						text.Append(field.DeclaringType.Name.StartsWith("<PrivateImpl") ? Names.Of(field.FieldType) : Names.Stable(field.Name));
						break;
					case TypeReference type:
						text.Append(Names.Of(type));
						FollowStateMachine(type);
						break;
					case Instruction jump:
						text.Append(At(jump));
						break;
					case Instruction[] jumps:
						text.AppendJoin(",", jumps.Select(At));
						break;
					case VariableDefinition variable:
						text.Append(variable.Index);
						break;
					case ParameterDefinition parameter:
						text.Append(parameter.Index);
						break;
					case IFormattable number:
						text.Append(number.ToString(null, System.Globalization.CultureInfo.InvariantCulture));
						break;
					case object other:
						text.Append(other);
						break;
				}
				text.Append('\n');
			}
			foreach (var handler in body.ExceptionHandlers)
			{
				text.Append(handler.HandlerType).Append(' ').Append(At(handler.TryStart)).Append(' ')
					.Append(At(handler.HandlerStart)).Append(' ').Append(Names.Of(handler.CatchType)).Append('\n');
			}
		}
		return (Short(text.ToString()), calls.ToArray());
	}
}

internal sealed class Snapshot
{
	public readonly Dictionary<string, GameType> Types = new();
	public readonly HashSet<string> Assemblies = new();

	public IEnumerable<GameType> Chain(string type)
	{
		while (Types.TryGetValue(type ?? "", out var found))
		{
			yield return found;
			type = found.Base;
		}
	}

	public void Save(string file)
	{
		using var writer = new StreamWriter(file, false, new UTF8Encoding(false)) { NewLine = "\n" };
		writer.WriteLine("# Снимок API игры для tools/gamecheck: только имена и хэши. Не редактировать.");
		writer.WriteLine("A\t" + string.Join("|", Assemblies.OrderBy(a => a, StringComparer.Ordinal)));
		// одно имя вызываемого метода повторяется тысячи раз — в файле вместо него номер
		var called = Types.Values.SelectMany(t => t.Methods).SelectMany(m => m.Calls).Distinct()
			.OrderBy(c => c, StringComparer.Ordinal).ToList();
		var number = called.Select((name, i) => (name, i)).ToDictionary(p => p.name, p => p.i);
		foreach (var name in called)
		{
			writer.WriteLine("C\t" + name);
		}
		foreach (var type in Types.Values.OrderBy(t => t.Name, StringComparer.Ordinal))
		{
			writer.WriteLine($"T\t{type.Name}\t{type.Base}\t{type.Kind}");
			foreach (var f in type.Fields.Values.OrderBy(f => f.Name, StringComparer.Ordinal))
			{
				// без хвостовых табуляций: их не пропускает проверка пробелов в CI
				writer.WriteLine($"F\t{f.Name}\t{f.Type}\t{f.Modifiers}\t{f.Const}".TrimEnd('\t'));
			}
			foreach (var m in type.Methods.OrderBy(m => m.Key, StringComparer.Ordinal))
			{
				writer.WriteLine($"M\t{m.Name}\t{string.Join("|", m.Types)}\t{string.Join("|", m.Params)}\t{m.Return}\t{m.Modifiers}\t{m.Hash}\t"
					+ string.Join(" ", m.Calls.Select(c => number[c])) + "\t" + m.Arity);
			}
		}
	}

	public static Snapshot Load(string file)
	{
		var snapshot = new Snapshot();
		var called = new List<string>();
		GameType type = null;
		static string[] Split(string text, char by) => text.Length == 0 ? Array.Empty<string>() : text.Split(by);
		foreach (var line in File.ReadLines(file))
		{
			var p = line.Split('\t');
			if (p[0] == "F" && p.Length < 5)
			{
				p = p.Concat(Enumerable.Repeat("", 5 - p.Length)).ToArray();
			}
			switch (p[0])
			{
				case "A":
					snapshot.Assemblies.UnionWith(p[1].Split('|'));
					break;
				case "C":
					called.Add(p[1]);
					break;
				case "T":
					type = new GameType { Name = p[1], Base = p[2], Kind = p[3] };
					snapshot.Types.Add(type.Name, type);
					break;
				case "F":
					type.Fields[p[1]] = new GameField { Name = p[1], Type = p[2], Modifiers = p[3], Const = p[4] };
					break;
				case "M":
					type.Methods.Add(new GameMethod
					{
						Name = p[1], Types = Split(p[2], '|'), Params = Split(p[3], '|'), Return = p[4], Modifiers = p[5], Hash = p[6],
						Calls = Split(p[7], ' ').Select(n => called[int.Parse(n)]).ToArray(), Arity = int.Parse(p[8])
					});
					break;
			}
		}
		if (snapshot.Types.Count == 0)
		{
			throw new InvalidDataException("это не снимок gamecheck: " + file);
		}
		return snapshot;
	}
}
