// Самопроверка сравнения на выдуманных сборках: файлы игры не нужны.
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class SelfTest
{
	private static int _failed;

	public static int Run()
	{
		var old = Game(false);
		var changed = Game(true);
		var mod = Mod(old.module);

		var same = Check(mod, old.assemblies, Game(false).assemblies, out _);
		Expect(same.Count == 0, "одинаковые версии (другой счётчик компилятора и nop) — без находок: " + string.Join("; ", same.Select(f => f.Member)));

		var findings = Check(mod, old.assemblies, changed.assemblies, out var notes);
		Has(findings, Level.Check, "Foo::Tick(System.Int32)", "тело метода с патчем");
		Has(findings, Level.Know, "Foo::Helper()", "тело используемого метода");
		Has(findings, Level.Broken, "Foo::Gone", "метод удалён");
		Has(findings, Level.Know, "Foo::Move(System.Int32)", "переименован параметр вызываемого метода: вызов работает");
		Expect(findings.Count(f => f.Member.Contains("Foo::Push") && f.Level == Level.Broken) == 1, "переименован параметр, который берёт патч: одна находка");
		Has(findings, Level.Broken, "Foo::Sink", "метод переехал к наследнику: прямой вызов сломан");
		Has(findings, Level.Broken, "Foo::_sunk", "поле переехало к наследнику: GetField у базового типа вернёт null");
		Has(findings, Level.Check, "Foo::_own", "obj.GetType(): поле пропало у одного из наследников");
		Expect(!findings.Any(f => f.Member.Contains("Foo::_kept")), "obj.GetType(): поле у наследника на месте, находки нет");
		Has(findings, Level.Know, "Foo::Open()", "метод стал virtual: вызов работает");
		Has(findings, Level.Broken, "Foo::Fixed()", "метод стал static");
		Has(findings, Level.Broken, "Foo::_secret", "поле из GetField удалено");
		Has(findings, Level.Broken, "Foo::_other", "поле из обёртки мода удалено");
		Has(findings, Level.Broken, "Foo::_typed", "изменён тип поля из патча");
		Has(findings, Level.Broken, "Game.Mode", "значения enum");
		Expect(findings.Any(f => f.CallsAdded.Contains("Game.Foo::Helper")), "добавленный вызов виден");
		Expect(notes.Any(n => n.Contains("имя не постоянное")), "непостоянное имя попадает в «не разобрано»");

		var file = Path.GetTempFileName();
		try
		{
			var deps = ModScan.Run(mod, old.assemblies.Assemblies).Deps.Values.ToList();
			old.assemblies.Take(Compare.Types(deps, old.assemblies)).Save(file);
			var loaded = Compare.Run(deps, Snapshot.Load(file), changed.assemblies.Take(Compare.Types(deps, changed.assemblies)), new SortedSet<string>());
			Expect(loaded.Select(f => f.Level + f.Member + f.What).SequenceEqual(findings.Select(f => f.Level + f.Member + f.What)),
				"сравнение со снимком из файла даёт то же самое");
		}
		finally
		{
			File.Delete(file);
		}
		Console.WriteLine(_failed == 0 ? "self-test: PASS" : $"self-test: FAIL ({_failed})");
		return _failed == 0 ? 0 : 1;
	}

	private static void Expect(bool ok, string what)
	{
		Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
		_failed += ok ? 0 : 1;
	}

	private static void Has(List<Finding> findings, Level level, string member, string what) =>
		Expect(findings.Any(f => f.Level == level && f.Member.Contains(member)), what + " → " + level + " " + member);

	private static List<Finding> Check(ModuleDefinition mod, GameAssemblies old, GameAssemblies now, out SortedSet<string> notes)
	{
		var scan = ModScan.Run(mod, old.Assemblies);
		var types = Compare.Types(scan.Deps.Values, old, now);
		notes = scan.Unresolved;
		return Compare.Run(scan.Deps.Values, old.Take(types), now.Take(types), notes);
	}

	private static ModuleDefinition Reload(AssemblyDefinition assembly)
	{
		var stream = new MemoryStream();
		assembly.Write(stream);
		stream.Position = 0;
		return ModuleDefinition.ReadModule(stream);
	}

	private static AssemblyDefinition Assembly(string name) =>
		AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition(name, new Version(1, 0)), name, ModuleKind.Dll);

	private static TypeDefinition Type(ModuleDefinition module, string space, string name, TypeReference baseType = null)
	{
		var type = new TypeDefinition(space, name, TypeAttributes.Public | TypeAttributes.Class, baseType ?? module.TypeSystem.Object);
		module.Types.Add(type);
		return type;
	}

	private static MethodDefinition Method(TypeDefinition type, string name, bool isStatic, Action<ILProcessor> body, params (string, TypeReference)[] parameters)
	{
		var method = new MethodDefinition(name, MethodAttributes.Public | (isStatic ? MethodAttributes.Static : 0), type.Module.TypeSystem.Void);
		foreach (var (parameter, parameterType) in parameters)
		{
			method.Parameters.Add(new ParameterDefinition(parameter, 0, parameterType));
		}
		var il = method.Body.GetILProcessor();
		body?.Invoke(il);
		il.Emit(OpCodes.Ret);
		type.Methods.Add(method);
		return method;
	}

	private static (ModuleDefinition module, GameAssemblies assemblies) Game(bool changed)
	{
		var assembly = Assembly("VoxelTycoon");
		var module = assembly.MainModule;
		var number = module.TypeSystem.Int32;
		var mode = new TypeDefinition("Game", "Mode", TypeAttributes.Public | TypeAttributes.Sealed, module.ImportReference(typeof(Enum)));
		module.Types.Add(mode);
		mode.Fields.Add(new FieldDefinition("value__", FieldAttributes.Public | FieldAttributes.SpecialName | FieldAttributes.RTSpecialName, number));
		mode.Fields.Add(new FieldDefinition("Fast", FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault, mode)
		{ Constant = changed ? 2 : 1 });

		var foo = Type(module, "Game", "Foo");
		if (!changed)
		{
			foo.Fields.Add(new FieldDefinition("_secret", FieldAttributes.Private, number));
			foo.Fields.Add(new FieldDefinition("_other", FieldAttributes.Private, number));
		}
		foo.Fields.Add(new FieldDefinition("_typed", FieldAttributes.Private, changed ? module.TypeSystem.Int64 : number));
		var helper = Method(foo, "Helper", true, il =>
		{
			il.Emit(OpCodes.Ldc_I4, changed ? 2 : 1);
			il.Emit(OpCodes.Pop);
		});
		Method(foo, "Tick", true, il =>
		{
			if (changed)
			{
				il.Emit(OpCodes.Call, helper);
			}
		}, ("amount", number));
		if (!changed)
		{
			Method(foo, "Gone", true, null);
		}
		Method(foo, "Push", true, null, (changed ? "force" : "amount", number));
		Method(foo, "Open", false, null).IsVirtual = changed;
		Method(foo, "Fixed", changed, null);
		var bar = Type(module, "Game", "Bar", foo);
		var baz = Type(module, "Game", "Baz", foo);
		Method(changed ? bar : foo, "Sink", true, null);
		(changed ? bar : foo).Fields.Add(new FieldDefinition("_sunk", FieldAttributes.Private, number));
		foreach (var child in new[] { bar, baz })
		{
			child.Fields.Add(new FieldDefinition("_kept", FieldAttributes.Private, number));
			if (!changed || child == bar)
			{
				child.Fields.Add(new FieldDefinition("_own", FieldAttributes.Private, number));
			}
		}
		Method(foo, "Move", true, null, (changed ? "distance" : "amount", number));
		// лямбда: счётчик компилятора в имени другой, а код тот же
		var closure = new TypeDefinition("", "<>c", TypeAttributes.NestedPrivate, module.TypeSystem.Object);
		foo.NestedTypes.Add(closure);
		var lambda = Method(closure, changed ? "<Same>b__7_0" : "<Same>b__3_0", true, null);
		Method(foo, "Same", true, il =>
		{
			il.Emit(OpCodes.Nop);
			il.Emit(OpCodes.Call, lambda);
		});
		var reloaded = Reload(assembly);
		return (reloaded, new GameAssemblies(new[] { reloaded }));
	}

	private static ModuleDefinition Mod(ModuleDefinition game)
	{
		var assembly = Assembly("Mod");
		var module = assembly.MainModule;
		var foo = module.ImportReference(game.GetType("Game.Foo"));
		var type = module.ImportReference(typeof(System.Type));
		var text = module.TypeSystem.String;
		var fromHandle = module.ImportReference(typeof(System.Type).GetMethod("GetTypeFromHandle"));
		var getField = module.ImportReference(typeof(System.Type).GetMethod("GetField", new[] { typeof(string) }));

		var harmony = new TypeReference("HarmonyLib", "HarmonyPatch", module, new AssemblyNameReference("0Harmony", new Version(2, 0)));
		module.AssemblyReferences.Add((AssemblyNameReference)harmony.Scope);
		var constructor = new MethodReference(".ctor", module.TypeSystem.Void, harmony) { HasThis = true };
		constructor.Parameters.Add(new ParameterDefinition(type));
		constructor.Parameters.Add(new ParameterDefinition(text));
		TypeDefinition Patch(string target)
		{
			var patch = Type(module, "Mod", target + "_Patch");
			var attribute = new CustomAttribute(constructor);
			attribute.ConstructorArguments.Add(new CustomAttributeArgument(type, foo));
			attribute.ConstructorArguments.Add(new CustomAttributeArgument(text, target));
			patch.CustomAttributes.Add(attribute);
			return patch;
		}
		var patches = new[] { Patch("Tick"), Patch("Push") };
		Method(patches[0], "Prefix", true, null, ("amount", module.TypeSystem.Int32), ("____typed", module.TypeSystem.Int32));
		Method(patches[1], "Prefix", true, null, ("amount", module.TypeSystem.Int32));

		var entry = Type(module, "Mod", "ModEntry");
		var list = new FieldDefinition("PatchClasses", FieldAttributes.Public | FieldAttributes.Static, new ArrayType(type));
		entry.Fields.Add(list);
		Method(entry, ".cctor", true, il =>
		{
			il.Emit(OpCodes.Ldc_I4, patches.Length);
			il.Emit(OpCodes.Newarr, type);
			for (var i = 0; i < patches.Length; i++)
			{
				il.Emit(OpCodes.Dup);
				il.Emit(OpCodes.Ldc_I4, i);
				il.Emit(OpCodes.Ldtoken, patches[i]);
				il.Emit(OpCodes.Call, fromHandle);
				il.Emit(OpCodes.Stelem_Ref);
			}
			il.Emit(OpCodes.Stsfld, list);
		});

		void Find(ILProcessor il, Action name)
		{
			il.Emit(OpCodes.Ldtoken, foo);
			il.Emit(OpCodes.Call, fromHandle);
			name();
			il.Emit(OpCodes.Callvirt, getField);
			il.Emit(OpCodes.Pop);
		}

		var user = Type(module, "Mod", "User");
		var wrapper = Method(user, "Get", true, il => Find(il, () => il.Emit(OpCodes.Ldarg_0)), ("name", text));
		// здесь тип известен только во время работы: это может быть любой наследник
		var target = new FieldDefinition("Target", FieldAttributes.Static, foo);
		user.Fields.Add(target);
		var peek = Method(user, "Peek", true, il =>
		{
			il.Emit(OpCodes.Ldarg_0);
			il.Emit(OpCodes.Callvirt, module.ImportReference(typeof(object).GetMethod("GetType")));
			il.Emit(OpCodes.Ldstr, "_kept");
			il.Emit(OpCodes.Callvirt, getField);
			il.Emit(OpCodes.Pop);
		}, ("target", foo));
		Method(user, "Look", true, il =>
		{
			il.Emit(OpCodes.Ldsfld, target);
			il.Emit(OpCodes.Call, peek);
			il.Emit(OpCodes.Ldsfld, target);
			il.Emit(OpCodes.Callvirt, module.ImportReference(typeof(object).GetMethod("GetType")));
			il.Emit(OpCodes.Ldstr, "_own");
			il.Emit(OpCodes.Callvirt, getField);
			il.Emit(OpCodes.Pop);
		});
		var dynamic = new FieldDefinition("Name", FieldAttributes.Static, text);
		user.Fields.Add(dynamic);
		Method(user, "Use", true, il =>
		{
			foreach (var (name, parameters) in new[] { ("Helper", 0), ("Gone", 0), ("Same", 0), ("Move", 1), ("Sink", 0) })
			{
				var called = new MethodReference(name, module.TypeSystem.Void, foo);
				for (var i = 0; i < parameters; i++)
				{
					called.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
					il.Emit(OpCodes.Ldc_I4_0);
				}
				il.Emit(OpCodes.Call, called);
			}
			foreach (var name in new[] { "Open", "Fixed" })
			{
				il.Emit(OpCodes.Ldnull);
				il.Emit(OpCodes.Callvirt, new MethodReference(name, module.TypeSystem.Void, foo) { HasThis = true });
			}
			Find(il, () => il.Emit(OpCodes.Ldstr, "_secret"));
			Find(il, () => il.Emit(OpCodes.Ldstr, "_sunk"));
			il.Emit(OpCodes.Ldstr, "_other");
			il.Emit(OpCodes.Call, wrapper);
			Find(il, () => il.Emit(OpCodes.Ldsfld, dynamic));
			il.Emit(OpCodes.Ldtoken, module.ImportReference(game.GetType("Game.Mode")));
			il.Emit(OpCodes.Pop);
		});
		return Reload(assembly);
	}
}
