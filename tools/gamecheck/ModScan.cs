// Что мод берёт у игры: цели патчей Harmony, ссылки из IL, переопределения и имена, которые он ищет отражением.
using Mono.Cecil;
using Mono.Cecil.Cil;

internal enum DepKind { Type, Field, Method, Property, Member }

internal sealed class Dep
{
	public DepKind Kind;
	public string Type;          // null — тип неизвестен, ищется по имени во всех типах снимка
	public string Name = "";
	public string[] Params;      // null — все перегрузки
	public string Return;
	public int Arity = -1;       // -1 — любое число параметров обобщения
	public bool Patched;
	public bool Reflection;      // имя ищется во время работы: отсутствие в обеих версиях не ошибка
	public bool Runtime;         // тип взят у объекта (obj.GetType()): член может быть только у наследника
	public SortedSet<string> Users = new(StringComparer.Ordinal);
	public SortedSet<string> Wanted = new(StringComparer.Ordinal); // параметры, которые патч берёт по имени

	public string Id => $"{Kind}|{Type}|{Name}|{(Params == null ? "*" : string.Join(",", Params))}|{Return}|{Patched}|{Arity}";

	public string Title => Kind == DepKind.Type ? Type
		: (Type ?? "?") + "::" + Name + (Params == null ? "" : "(" + string.Join(", ", Params) + ")");
}

/// <summary>Значение на стеке при разборе IL.</summary>
internal sealed record Value
{
	public string Kind;                        // str, type, obj, array, param, typeofparam, genarg, int
	public HashSet<string> Strings;
	public TypeReference Type;
	public bool Runtime;                      // type от obj.GetType(): на деле может быть наследник Type
	public int Index;
	public Value[] Items;
}

/// <summary>Метод мода, который передаёт свои параметры дальше в поиск по имени.</summary>
internal sealed record Sink(DepKind Kind, Value Type, Value Name, Value Params);

internal sealed class ModScan
{
	public readonly Dictionary<string, Dep> Deps = new();
	public readonly SortedSet<string> Unresolved = new(StringComparer.Ordinal);
	private readonly HashSet<string> _game;
	private readonly ModuleDefinition _module;
	private readonly Dictionary<string, HashSet<Sink>> _sinks = new();
	private readonly HashSet<string> _calledSinks = new();
	private bool _record;

	private ModScan(ModuleDefinition module, HashSet<string> gameAssemblies)
	{
		_module = module;
		_game = gameAssemblies;
	}

	public static ModScan Run(ModuleDefinition module, HashSet<string> gameAssemblies)
	{
		var scan = new ModScan(module, gameAssemblies);
		var types = module.GetTypes().ToList();
		var methods = types.SelectMany(t => t.Methods).Where(m => m.HasBody).ToList();
		// сначала собираем обёртки (обёртка над обёрткой — следующим проходом), потом зависимости
		for (var round = 0; round < 8; round++)
		{
			var before = scan._sinks.Values.Sum(s => s.Count);
			foreach (var method in methods)
			{
				scan.Walk(method);
			}
			if (scan._sinks.Values.Sum(s => s.Count) == before)
			{
				break;
			}
		}
		scan._record = true;
		foreach (var method in methods)
		{
			scan.Walk(method);
			scan.References(method);
		}
		foreach (var type in types)
		{
			scan.Declarations(type);
		}
		scan.Patches(types);
		foreach (var sink in scan._sinks.Keys.Where(k => !scan._calledSinks.Contains(k)))
		{
			scan.Unresolved.Add("поиск по имени из параметра, но постоянных вызовов не видно: " + sink);
		}
		return scan;
	}

	private static string Owner(TypeReference type)
	{
		while (type.DeclaringType != null && type.Name.StartsWith("<"))
		{
			type = type.DeclaringType;
		}
		return type.DeclaringType == null ? type.Name : type.DeclaringType.Name + "." + type.Name;
	}

	public bool IsGame(TypeReference type)
	{
		if (type == null || type is GenericParameter)
		{
			return false;
		}
		type = type.GetElementType();
		return type.Scope != null && _game.Contains(type.Scope.Name.Replace(".dll", "")) && type.Module == _module && type is not TypeDefinition;
	}

	private Dep Add(Dep dep, string user)
	{
		if (!Deps.TryGetValue(dep.Id, out var existing))
		{
			Deps.Add(dep.Id, existing = dep);
		}
		existing.Reflection &= dep.Reflection;
		existing.Runtime &= dep.Runtime;
		existing.Users.Add(user);
		existing.Wanted.UnionWith(dep.Wanted);
		return existing;
	}

	private void AddType(TypeReference type, string user)
	{
		switch (type)
		{
			case GenericInstanceType generic:
				foreach (var argument in generic.GenericArguments)
				{
					AddType(argument, user);
				}
				AddType(generic.ElementType, user);
				return;
			case TypeSpecification specification:
				AddType(specification.ElementType, user);
				return;
		}
		if (IsGame(type))
		{
			Add(new Dep { Kind = DepKind.Type, Type = Names.Of(type) }, user);
		}
	}

	private void References(MethodDefinition method)
	{
		var user = Owner(method.DeclaringType);
		foreach (var variable in method.Body.Variables)
		{
			AddType(variable.VariableType, user);
		}
		foreach (var instruction in method.Body.Instructions)
		{
			switch (instruction.Operand)
			{
				case MethodReference called:
					var declaring = called.DeclaringType;
					if (declaring is GenericInstanceType generic)
					{
						AddType(generic, user);
						declaring = generic.ElementType;
					}
					if (called is GenericInstanceMethod instance)
					{
						foreach (var argument in instance.GenericArguments)
						{
							AddType(argument, user);
						}
					}
					if (declaring is not ArrayType && IsGame(declaring))
					{
						var element = called.GetElementMethod();
						Add(new Dep
						{
							Kind = DepKind.Method, Type = Names.Of(declaring), Name = element.Name,
							Params = element.Parameters.Select(p => Names.Of(p.ParameterType)).ToArray(),
							Return = Names.Of(element.ReturnType), Arity = element.GenericParameters.Count
						}, user);
					}
					break;
				case FieldReference field:
					var owner = field.DeclaringType;
					AddType(owner, user);
					if (IsGame(owner.GetElementType()))
					{
						Add(new Dep { Kind = DepKind.Field, Type = Names.Of(owner.GetElementType()), Name = field.Name, Return = Names.Of(field.FieldType) }, user);
					}
					break;
				case TypeReference type:
					AddType(type, user);
					break;
			}
		}
	}

	// Базы, интерфейсы, поля и сигнатуры мода: типы игры в них тоже зависимости. Переопределение
	// виртуального метода игры молча перестаёт вызываться, если игра его переименовала.
	private void Declarations(TypeDefinition type)
	{
		var user = Owner(type);
		AddType(type.BaseType, user);
		foreach (var implemented in type.Interfaces)
		{
			AddType(implemented.InterfaceType, user);
		}
		foreach (var field in type.Fields)
		{
			AddType(field.FieldType, user);
		}
		var baseType = type.BaseType;
		while (baseType != null && baseType.GetElementType() is TypeDefinition own)
		{
			baseType = own.BaseType;
		}
		foreach (var method in type.Methods)
		{
			AddType(method.ReturnType, user);
			foreach (var parameter in method.Parameters)
			{
				AddType(parameter.ParameterType, user);
			}
			// override без new slot у наследника типа игры
			if (method.IsVirtual && !method.IsNewSlot && baseType != null && IsGame(baseType.GetElementType()))
			{
				Add(new Dep
				{
					Kind = DepKind.Method, Type = Names.Of(baseType.GetElementType()), Name = method.Name,
					Params = method.Parameters.Select(p => Names.Of(p.ParameterType)).ToArray()
				}, user + " (override)");
			}
		}
	}

	// ── разбор стека ─────────────────────────────────────────────────────────

	private static Value Str(string text) => new() { Kind = "str", Strings = new HashSet<string> { text } };

	private void Walk(MethodDefinition method)
	{
		var stack = new List<Value>();
		var locals = new Dictionary<int, Value>();
		var saved = new Dictionary<Instruction, List<Value>>();
		var falls = true;
		Value Pop()
		{
			if (stack.Count == 0)
			{
				return null;
			}
			var top = stack[^1];
			stack.RemoveAt(stack.Count - 1);
			return top;
		}
		foreach (var instruction in method.Body.Instructions)
		{
			if (saved.TryGetValue(instruction, out var other))
			{
				// две ветки тернарного оператора сходятся: имя может быть любым из двух
				if (!falls)
				{
					stack = other;
				}
				else if (stack.Count == other.Count && stack.Count > 0 && stack[^1]?.Kind == "str" && other[^1]?.Kind == "str")
				{
					stack[^1] = new Value { Kind = "str", Strings = stack[^1].Strings.Union(other[^1].Strings).ToHashSet() };
				}
			}
			else if (!falls)
			{
				stack.Clear();
			}
			falls = true;
			var code = instruction.OpCode.Code;
			switch (code)
			{
				case Code.Ldstr:
					stack.Add(Str((string)instruction.Operand));
					continue;
				case Code.Ldtoken:
					stack.Add(instruction.Operand is GenericParameter { Type: GenericParameterType.Method } g
						? new Value { Kind = "genarg", Index = g.Position }
						: instruction.Operand is TypeReference t ? new Value { Kind = "type", Type = t } : null);
					continue;
				case Code.Ldarg_0: case Code.Ldarg_1: case Code.Ldarg_2: case Code.Ldarg_3: case Code.Ldarg_S: case Code.Ldarg:
				case Code.Ldarga: case Code.Ldarga_S:
					var at = code switch { Code.Ldarg_0 => 0, Code.Ldarg_1 => 1, Code.Ldarg_2 => 2, Code.Ldarg_3 => 3,
						_ => ((ParameterDefinition)instruction.Operand).Sequence };
					var index = method.HasThis ? at - 1 : at;
					stack.Add(index < 0 ? new Value { Kind = "obj", Type = method.DeclaringType }
						: index < method.Parameters.Count ? new Value { Kind = "param", Index = index, Type = method.Parameters[index].ParameterType } : null);
					continue;
				case Code.Ldloc_0: case Code.Ldloc_1: case Code.Ldloc_2: case Code.Ldloc_3: case Code.Ldloc_S: case Code.Ldloc:
				case Code.Ldloca: case Code.Ldloca_S:
					var slot = code switch { Code.Ldloc_0 => 0, Code.Ldloc_1 => 1, Code.Ldloc_2 => 2, Code.Ldloc_3 => 3,
						_ => ((VariableDefinition)instruction.Operand).Index };
					stack.Add(locals.TryGetValue(slot, out var local) && local != null ? local
						: new Value { Kind = "obj", Type = method.Body.Variables[slot].VariableType });
					continue;
				case Code.Stloc_0: case Code.Stloc_1: case Code.Stloc_2: case Code.Stloc_3: case Code.Stloc_S: case Code.Stloc:
					var target = code switch { Code.Stloc_0 => 0, Code.Stloc_1 => 1, Code.Stloc_2 => 2, Code.Stloc_3 => 3,
						_ => ((VariableDefinition)instruction.Operand).Index };
					locals[target] = Pop();
					continue;
				case Code.Ldfld: case Code.Ldsfld:
					if (code == Code.Ldfld)
					{
						Pop();
					}
					stack.Add(new Value { Kind = "obj", Type = ((FieldReference)instruction.Operand).FieldType });
					continue;
				case Code.Ldc_I4_0: case Code.Ldc_I4_1: case Code.Ldc_I4_2: case Code.Ldc_I4_3: case Code.Ldc_I4_4:
				case Code.Ldc_I4_5: case Code.Ldc_I4_6: case Code.Ldc_I4_7: case Code.Ldc_I4_8:
					stack.Add(new Value { Kind = "int", Index = code - Code.Ldc_I4_0 });
					continue;
				case Code.Ldc_I4_S: case Code.Ldc_I4:
					stack.Add(new Value { Kind = "int", Index = Convert.ToInt32(instruction.Operand) });
					continue;
				case Code.Newarr:
					var length = Pop();
					stack.Add(new Value { Kind = "array", Items = new Value[length?.Kind == "int" && length.Index is >= 0 and < 32 ? length.Index : 0] });
					continue;
				case Code.Dup:
					stack.Add(stack.Count > 0 ? stack[^1] : null);
					continue;
				case Code.Stelem_Ref:
					var item = Pop();
					var position = Pop();
					var array = Pop();
					if (array?.Kind == "array" && position?.Kind == "int" && position.Index < array.Items.Length)
					{
						array.Items[position.Index] = item;
					}
					continue;
				case Code.Castclass: case Code.Isinst: case Code.Unbox_Any:
					Pop();
					stack.Add(new Value { Kind = "obj", Type = (TypeReference)instruction.Operand });
					continue;
				case Code.Box:
					continue;
				case Code.Call: case Code.Callvirt: case Code.Newobj:
					Call(method, (MethodReference)instruction.Operand, code == Code.Newobj, stack, Pop);
					continue;
				case Code.Br: case Code.Br_S:
					saved[(Instruction)instruction.Operand] = new List<Value>(stack);
					falls = false;
					continue;
				case Code.Ret: case Code.Throw: case Code.Leave: case Code.Leave_S: case Code.Rethrow: case Code.Endfinally:
					falls = false;
					continue;
			}
			for (var i = Count(instruction.OpCode.StackBehaviourPop); i > 0; i--)
			{
				Pop();
			}
			for (var i = Count(instruction.OpCode.StackBehaviourPush); i > 0; i--)
			{
				stack.Add(null);
			}
		}
	}

	private static int Count(StackBehaviour behaviour)
	{
		var name = behaviour.ToString();
		return name is "Pop0" or "Push0" or "Varpop" or "Varpush" or "PopAll" ? 0 : name.Split('_').Length;
	}

	private void Call(MethodDefinition caller, MethodReference called, bool isNew, List<Value> stack, Func<Value> pop)
	{
		var args = new Value[called.Parameters.Count];
		for (var i = args.Length - 1; i >= 0; i--)
		{
			args[i] = pop();
		}
		var self = called.HasThis && !isNew ? pop() : null;
		var owner = called.DeclaringType.FullName;
		var name = called.Name;
		Value result = null;

		if (owner == "System.Type" && name == "GetTypeFromHandle")
		{
			result = args[0];
		}
		else if (owner == "System.Object" && name == "GetType")
		{
			result = self?.Kind == "param" ? new Value { Kind = "typeofparam", Index = self.Index, Type = self.Type }
				: self?.Type != null ? new Value { Kind = "type", Type = self.Type, Runtime = true } : null;
		}
		else if ((owner == "System.Type" || owner == "System.Reflection.TypeInfo") && args.Length > 0 && IsString(called.Parameters[0])
			&& name is "GetField" or "GetMethod" or "GetProperty" or "GetEvent" or "GetNestedType" or "GetMember")
		{
			var types = args.Skip(1).FirstOrDefault(a => a?.Kind == "array");
			Lookup(caller, name, Kind(name), self, args[0], types);
		}
		else if (owner == "System.Type" && name == "GetConstructor")
		{
			Lookup(caller, name, DepKind.Method, self, Str(".ctor"), args.FirstOrDefault(a => a?.Kind == "array"));
		}
		else if (name == "GetType" && args.Length > 0 && IsString(called.Parameters[0]) && owner is "System.Type" or "System.Reflection.Assembly")
		{
			Lookup(caller, name, DepKind.Type, null, args[0], null);
		}
		else if (owner == "HarmonyLib.AccessTools")
		{
			if (name is "TypeByName")
			{
				Lookup(caller, name, DepKind.Type, null, args[0], null);
			}
			else if (name.EndsWith("FieldRefAccess") && args.Length == 1 && IsString(called.Parameters[0])
				&& called is GenericInstanceMethod generic)
			{
				// Harmony бросает исключение, если тип поля не тот, что просит мод
				Lookup(caller, name, DepKind.Field, new Value { Kind = "type", Type = generic.GenericArguments[0] }, args[0], null,
					generic.GenericArguments.Count > 1 && generic.GenericArguments[1].FullName != "System.Object" ? Names.Of(generic.GenericArguments[1]) : null);
			}
			else if (args.Length > 1 && called.Parameters[0].ParameterType.FullName == "System.Type" && IsString(called.Parameters[1]))
			{
				Lookup(caller, name, Kind(name), args[0], args[1], args.Length > 2 && args[2]?.Kind == "array" ? args[2] : null);
			}
			else if (args.Length > 0 && IsString(called.Parameters[0]) && args[0]?.Kind == "str")
			{
				foreach (var full in args[0].Strings.Select(s => s.Split(':')).Where(p => p.Length == 2))
				{
					Lookup(caller, name, Kind(name), new Value { Kind = "typename", Strings = new HashSet<string> { full[0] } }, Str(full[1]), null);
				}
			}
			else if (name.Contains("Constructor") && args.Length > 0)
			{
				Lookup(caller, name, DepKind.Method, args[0], Str(".ctor"), args.Length > 1 && args[1]?.Kind == "array" ? args[1] : null);
			}
		}
		else if (called.GetElementMethod() is MethodDefinition own && _sinks.TryGetValue(own.FullName, out var sinks))
		{
			_calledSinks.Add(own.FullName);
			var generics = (called as GenericInstanceMethod)?.GenericArguments;
			Value At(Value source)
			{
				return source?.Kind switch
				{
					"param" => source.Index < args.Length ? args[source.Index] : null,
					"typeofparam" => source.Index >= args.Length || args[source.Index] == null ? null
						: args[source.Index].Kind == "param" ? new Value { Kind = "typeofparam", Index = args[source.Index].Index, Type = args[source.Index].Type }
						: args[source.Index].Type != null ? new Value { Kind = "type", Type = args[source.Index].Type, Runtime = true } : null,
					"genarg" => generics != null && source.Index < generics.Count ? new Value { Kind = "type", Type = generics[source.Index] } : null,
					_ => source
				};
			}
			foreach (var sink in sinks.ToList())
			{
				Lookup(caller, own.Name, sink.Kind, At(sink.Type), At(sink.Name), At(sink.Params));
			}
		}

		if (isNew)
		{
			stack.Add(new Value { Kind = "obj", Type = called.DeclaringType });
		}
		else if (called.ReturnType.FullName != "System.Void")
		{
			// тип результата обобщённого метода не подставляется: такой объект считается неизвестным
			stack.Add(result ?? (called.ReturnType.ContainsGenericParameter ? null : new Value { Kind = "obj", Type = called.ReturnType }));
		}
	}

	private static bool IsString(ParameterDefinition parameter) => parameter.ParameterType.FullName == "System.String";

	private static DepKind Kind(string method) => method.Contains("Field") ? DepKind.Field
		: method.Contains("Property") ? DepKind.Property
		: method.Contains("Method") || method.Contains("Delegate") ? DepKind.Method
		: DepKind.Member;

	private void Lookup(MethodDefinition caller, string what, DepKind kind, Value type, Value name, Value types, string fieldType = null)
	{
		var parametric = name?.Kind == "param" || type?.Kind is "param" or "typeofparam" or "genarg";
		if (parametric)
		{
			if (!_sinks.TryGetValue(caller.FullName, out var set))
			{
				_sinks.Add(caller.FullName, set = new HashSet<Sink>());
			}
			if (set.Count < 32 && !set.Any(s => s.Kind == kind && Same(s.Type, type) && Same(s.Name, name)))
			{
				set.Add(new Sink(kind, type, name, types));
			}
			return;
		}
		if (!_record)
		{
			return;
		}
		var user = Owner(caller.DeclaringType);
		var where = user + "." + caller.Name + " → " + what;
		if (name?.Kind != "str")
		{
			Unresolved.Add(where + ": имя не постоянное" + (type?.Type != null ? " (тип " + type.Type.Name + ")" : ""));
			return;
		}
		if (kind == DepKind.Type)
		{
			foreach (var full in name.Strings.Select(s => s.Split(',')[0].Replace('+', '/')))
			{
				if (full.StartsWith("VoxelTycoon") || full.StartsWith("UnityEngine"))
				{
					Add(new Dep { Kind = kind, Type = full, Reflection = true }, user);
				}
				else
				{
					Unresolved.Add(where + "(\"" + full + "\"): тип не из игры или имя неполное");
				}
			}
			return;
		}
		string typeName = null;
		if (type?.Kind == "typename")
		{
			typeName = type.Strings.First();
		}
		else if (type?.Type != null && type.Kind is "type" or "obj")
		{
			// obj.GetType(), где obj — класс мода: искать надо у ближайшего базового класса игры
			var reference = type.Type.GetElementType();
			while (reference is TypeDefinition own && own.BaseType != null)
			{
				reference = own.BaseType.GetElementType();
			}
			if (IsGame(reference))
			{
				typeName = Names.Of(reference);
			}
			else if (reference.FullName is not ("System.Object" or "System.Type" or "System.ValueType"))
			{
				return; // член библиотеки .NET или самого мода
			}
		}
		var parameters = types != null && types.Items.All(i => i?.Kind == "type") ? types.Items.Select(i => Names.Of(i.Type)).ToArray() : null;
		foreach (var member in name.Strings)
		{
			if (typeName == null)
			{
				Unresolved.Add(where + "(\"" + member + "\"): тип неизвестен, ищу имя во всех используемых типах");
			}
			Add(new Dep { Kind = kind, Type = typeName, Name = member, Params = parameters, Return = fieldType, Reflection = true,
				Runtime = type != null && (type.Runtime || type.Kind == "obj") }, user);
		}
	}

	private static bool Same(Value a, Value b) => a?.Kind == b?.Kind && a?.Index == b?.Index
		&& a?.Type?.FullName == b?.Type?.FullName && (a?.Strings == null ? b?.Strings == null : b?.Strings != null && a.Strings.SetEquals(b.Strings));

	// ── патчи Harmony ────────────────────────────────────────────────────────

	private sealed class Target
	{
		public TypeReference Type;
		public string TypeName;
		public string Name;
		public int MethodType;
		public string[] Params;
		public int[] ArgumentKinds;

		public Target With(CustomAttribute attribute)
		{
			var result = (Target)MemberwiseClone();
			var strings = 0;
			foreach (var argument in attribute.ConstructorArguments)
			{
				var type = argument.Type.FullName;
				if (type == "System.Type")
				{
					result.Type = (TypeReference)argument.Value;
				}
				else if (type == "System.String")
				{
					// [HarmonyPatch("Тип", "Метод")] — первая строка из двух это тип
					if (strings++ == 0 && attribute.ConstructorArguments.Count(a => a.Type.FullName == "System.String") == 2)
					{
						result.TypeName = (string)argument.Value;
					}
					else
					{
						result.Name = (string)argument.Value;
					}
				}
				else if (type == "HarmonyLib.MethodType")
				{
					result.MethodType = Convert.ToInt32(argument.Value);
				}
				else if (type == "System.Type[]")
				{
					result.Params = ((CustomAttributeArgument[])argument.Value).Select(a => Names.Of((TypeReference)a.Value)).ToArray();
				}
				else if (type == "HarmonyLib.ArgumentType[]")
				{
					result.ArgumentKinds = ((CustomAttributeArgument[])argument.Value).Select(a => Convert.ToInt32(a.Value)).ToArray();
				}
			}
			return result;
		}
	}

	private static IEnumerable<CustomAttribute> Harmony(ICustomAttributeProvider provider) =>
		provider.CustomAttributes.Where(a => a.AttributeType.FullName == "HarmonyLib.HarmonyPatch");

	private void Patches(List<TypeDefinition> types)
	{
		var list = new List<TypeDefinition>();
		var init = types.FirstOrDefault(t => t.Name == "ModEntry")?.Methods.FirstOrDefault(m => m.Name == ".cctor");
		var store = init?.Body.Instructions.FirstOrDefault(i => i.OpCode.Code == Code.Stsfld && ((FieldReference)i.Operand).Name == "PatchClasses");
		for (var i = store?.Previous; i != null && i.OpCode.Code != Code.Stsfld; i = i.Previous)
		{
			if (i.OpCode.Code == Code.Ldtoken && i.Operand is TypeDefinition patch)
			{
				list.Add(patch);
			}
		}
		if (list.Count == 0)
		{
			Unresolved.Add("список ModEntry.PatchClasses не найден: взяты все классы с [HarmonyPatch]");
			list = types.Where(t => Harmony(t).Any() || t.Methods.Any(m => Harmony(m).Any())).ToList();
		}
		foreach (var patch in list)
		{
			Patch(patch);
		}
	}

	private void Patch(TypeDefinition patch)
	{
		var user = Owner(patch);
		var common = Harmony(patch).Aggregate(new Target(), (t, a) => t.With(a));
		var found = false;
		var own = new List<(Target target, List<MethodDefinition> methods)>();
		var shared = new List<MethodDefinition>();
		foreach (var method in patch.Methods)
		{
			var isPatch = method.Name is "Prefix" or "Postfix" or "Transpiler" or "Finalizer"
				|| method.CustomAttributes.Any(a => a.AttributeType.Name is "HarmonyPrefix" or "HarmonyPostfix" or "HarmonyTranspiler" or "HarmonyFinalizer");
			if (Harmony(method).Any())
			{
				own.Add((Harmony(method).Aggregate(common, (t, a) => t.With(a)), new List<MethodDefinition> { method }));
			}
			else if (isPatch)
			{
				shared.Add(method);
			}
			if (method.Name is "TargetMethod" or "TargetMethods" || method.CustomAttributes.Any(a => a.AttributeType.Name.StartsWith("HarmonyTargetMethod")))
			{
				// код не выполняется: берём имена, которые он ищет отражением
				var targets = Deps.Values.Where(d => d.Users.Contains(user) && d.Reflection && d.Kind != DepKind.Type).ToList();
				foreach (var dep in targets)
				{
					Deps.Remove(dep.Id);
					dep.Patched = true;
					Add(dep, user);
					found = true;
				}
				if (!found)
				{
					Unresolved.Add("цель патча: " + user + "." + method.Name);
				}
				found = true;
			}
		}
		if (shared.Count > 0 && (common.Name != null || common.MethodType == 3))
		{
			own.Add((common, shared));
		}
		foreach (var (target, methods) in own)
		{
			found |= AddTarget(user, target, methods);
		}
		if (!found)
		{
			Unresolved.Add("цель патча: " + user);
		}
	}

	private bool AddTarget(string user, Target target, List<MethodDefinition> methods)
	{
		// typeof(Базовый<A,B>): метод объявлен в самом обобщении
		var type = target.Type != null ? Names.Of(target.Type.GetElementType()) : target.TypeName;
		var name = target.MethodType switch
		{
			1 => target.Name == null ? null : "get_" + target.Name,
			2 => target.Name == null ? null : "set_" + target.Name,
			3 => ".ctor",
			4 => ".cctor",
			_ => target.Name
		};
		if (type == null || name == null)
		{
			return false;
		}
		if (target.Type != null && !IsGame(target.Type))
		{
			Unresolved.Add("цель патча вне библиотек игры: " + user + " → " + type + "::" + name);
			return true;
		}
		var parameters = target.Params;
		if (parameters != null && target.ArgumentKinds != null)
		{
			parameters = parameters.Select((p, i) => i < target.ArgumentKinds.Length && target.ArgumentKinds[i] is 1 or 2 ? p + "&" : p).ToArray();
		}
		var dep = new Dep { Kind = DepKind.Method, Type = type, Name = name, Params = parameters, Patched = true };
		foreach (var parameter in methods.Where(m => m.Name != "Transpiler").SelectMany(m => m.Parameters))
		{
			if (parameter.Name.StartsWith("___"))
			{
				Add(new Dep { Kind = DepKind.Field, Type = type, Name = parameter.Name.Substring(3) }, user);
			}
			else if (!parameter.Name.StartsWith("__"))
			{
				dep.Wanted.Add(parameter.Name);
			}
		}
		Add(dep, user);
		return true;
	}
}
