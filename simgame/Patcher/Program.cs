using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

// Готовит библиотеки Unity к работе без движка. Файлы игры не меняются: результат лежит в папке сборки.
//   open <Managed> <out>             копии, где видно внутренние члены: против них собирается Engine
//   link <open> <Engine.dll> <Managed> <out> тела вызовов движка ведут в Engine; чего там нет, возвращает пустое значение
//   mod <mod.dll> <Engine.dll> <Managed> <out.dll> копия мода, у которой часы и порты берутся из Engine
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 3 && args[0] == "open") return Open(args[1], args[2]);
        if (args.Length == 5 && args[0] == "link") return Link(args[1], args[2], args[3], args[4]);
        if (args.Length == 5 && args[0] == "mod") return Mod(args[1], args[2], args[3], args[4]);
        Console.Error.WriteLine("SimPatcher open <Managed> <out> | link <open> <Engine.dll> <Managed> <out> | mod <mod.dll> <Engine.dll> <Managed> <out.dll>");
        return 2;
    }

    private static IEnumerable<string> UnityFiles(string folder) =>
        Directory.GetFiles(folder, "UnityEngine*.dll").Where(f => Path.GetFileName(f) is not ("UnityEngine.dll" or "UnityEngine.UI.dll")).OrderBy(f => f, StringComparer.Ordinal);

    private static ReaderParameters Reader(params string[] folders)
    {
        var resolver = new DefaultAssemblyResolver();
        foreach (string folder in folders) resolver.AddSearchDirectory(folder);
        return new ReaderParameters { AssemblyResolver = resolver };
    }

    private static int Open(string managed, string output)
    {
        Directory.CreateDirectory(output);
        foreach (string file in UnityFiles(managed))
        {
            using var module = ModuleDefinition.ReadModule(file, Reader(managed));
            foreach (var type in module.GetTypes())
            {
                if (type.IsNested) type.IsNestedPublic = true;
                else type.IsPublic = true;
                // виртуальные не трогаем: наследники в игре объявлены с прежней видимостью
                foreach (var method in type.Methods.Where(m => !m.IsVirtual && !m.IsPublic)) method.IsPublic = true;
                foreach (var field in type.Fields.Where(f => !f.IsPublic && !type.Events.Any(e => e.Name == f.Name)))
                {
                    field.IsPublic = true;
                    // скрытое поле Unity сохраняет только с этой пометкой; открыв его, нельзя это потерять
                    if (!field.CustomAttributes.Any(a => a.AttributeType.Name == "SerializeField")) field.IsNotSerialized = true;
                }
            }
            if (module.GetType("UnityEngine.Object") is { } root)
            {
                root.Fields.Add(new FieldDefinition("__sim", FieldAttributes.Public | FieldAttributes.NotSerialized, module.TypeSystem.Object));
            }
            module.Write(Path.Combine(output, Path.GetFileName(file)));
        }
        return 0;
    }

    private static int Mod(string file, string engineFile, string managed, string output)
    {
        using var engine = ModuleDefinition.ReadModule(engineFile, Reader(managed));
        using var module = ModuleDefinition.ReadModule(file, Reader(managed));
        var ours = engine.GetType("SimGame.Engine.Shifted").Methods.Where(m => m.IsPublic).ToDictionary(m => m.Name, m => module.ImportReference(m));
        var calls = new Dictionary<string, string>
        {
            ["System.DateTime::get_UtcNow"] = "UtcNow",
            ["System.DateTime::get_Now"] = "Now",
            ["System.Diagnostics.Stopwatch::GetTimestamp"] = "Timestamp",
            ["System.Environment::get_TickCount"] = "TickCount",
            ["System.Threading.Thread::Sleep"] = "Sleep",
        };
        var quick = engine.GetType("SimGame.Engine.Quick").Methods.Where(m => m.IsPublic).ToDictionary(m => m.Name, m => module.ImportReference(m));
        int clocks = 0, ports = 0, slots = 0, journals = 0, waits = 0;
        foreach (var method in module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody))
        {
            // чья ячейка, Quick не спрашивает: незачем и узнавать
            bool plain = method.DeclaringType.Name == "SharedState" && method.Name is "Get" or "Raw" or "Set";
            foreach (var line in method.Body.Instructions.ToArray())
            {
                if (plain && line.Operand is MethodReference { Name: "get_CurrentDomain" })
                {
                    line.OpCode = OpCodes.Ldnull;
                    line.Operand = null;
                    continue;
                }
                if (line.Operand is MethodReference called && calls.TryGetValue(called.DeclaringType.FullName + "::" + called.Name, out string name)
                    && called.Parameters.All(p => p.ParameterType.MetadataType == MetadataType.Int32))
                {
                    line.Operand = ours[name];
                    clocks++;
                }
                else if (method.DeclaringType.Name == "LagDelayer" && line.Operand is MethodReference { Name: "Wait", Parameters.Count: 1 } wait && wait.DeclaringType.Name == "ManualResetEventSlim")
                {
                    line.OpCode = OpCodes.Call;
                    line.Operand = ours["Wait"];
                    waits++;
                }
                else if (line.Operand is MethodReference slot && slot.DeclaringType.FullName == "System.AppDomain" && slot.Name is "GetData" or "SetData" && slot.Parameters.Count == (slot.Name == "GetData" ? 1 : 2))
                {
                    line.OpCode = OpCodes.Call;
                    line.Operand = quick[slot.Name];
                    slots++;
                }
                else if (line.Operand is MethodReference { Name: "AppendAllText", Parameters.Count: 2 } append && append.DeclaringType.FullName == "System.IO.File")
                {
                    line.Operand = quick[append.Name];
                    journals++;
                }
                else if (line.OpCode == OpCodes.Ldc_I4 && line.Operand is 25566 or 25567)
                {
                    method.Body.GetILProcessor().InsertAfter(line, Instruction.Create(OpCodes.Call, ours["Port"]));
                    ports++;
                }
            }
        }
        if (clocks == 0 || ports == 0 || slots == 0 || journals == 0 || waits == 0) throw new InvalidOperationException("the mod has no clocks, ports, shared slots, journals or delay line to move");
        module.Write(output);
        Console.WriteLine($"{clocks} clocks, {ports} ports and {slots} shared slots of the mod are moved");
        return 0;
    }

    private static string Key(MethodReference m, int skip = 0) =>
        $"{m.Name}`{m.GenericParameters.Count}({string.Join(",", m.Parameters.Skip(skip).Select(p => p.ParameterType.FullName))})";

    private static int Link(string open, string engineFile, string managed, string output)
    {
        Directory.CreateDirectory(output);
        using var engine = ModuleDefinition.ReadModule(engineFile, Reader(open, managed));
        var stubs = new Dictionary<string, TypeDefinition>();
        foreach (var type in engine.GetTypes())
        {
            foreach (var mark in type.CustomAttributes.Where(a => a.AttributeType.Name == "StandsForAttribute"))
            {
                stubs.Add((string)mark.ConstructorArguments[0].Value, type);
            }
        }
        var hit = engine.GetType("SimGame.Engine.Missing").Methods.Single(m => m.Name == "Hit");
        var missing = new List<string>();
        var problems = new List<string>();
        int linked = 0;
        foreach (string file in UnityFiles(open))
        {
            using var module = ModuleDefinition.ReadModule(file, Reader(open, managed));
            foreach (var type in module.GetTypes())
            {
                stubs.Remove(type.FullName, out var stub);
                var ours = stub?.Methods.Where(m => m.IsPublic && m.IsStatic && !m.IsConstructor).ToList() ?? new List<MethodDefinition>();
                foreach (var method in type.Methods)
                {
                    bool native = !method.HasBody && (method.IsInternalCall || method.IsPInvokeImpl);
                    var mine = ours.FirstOrDefault(m => method.IsStatic
                        ? Key(m) == Key(method)
                        : m.Parameters.Count == method.Parameters.Count + 1 && m.Parameters[0].Name == "self" && Key(m, 1) == Key(method));
                    if (mine == null && !native) continue;
                    method.IsInternalCall = false;
                    // присвоение PInvokeInfo само возвращает признак, поэтому снимаем его вторым
                    method.PInvokeInfo = null;
                    method.IsPInvokeImpl = false;
                    method.ImplAttributes = MethodImplAttributes.IL | MethodImplAttributes.Managed;
                    var body = method.Body = new MethodBody(method);
                    var il = body.GetILProcessor();
                    if (mine != null)
                    {
                        ours.Remove(mine);
                        linked++;
                        Call(module, method, mine, il);
                        continue;
                    }
                    if (Remember(module, engine, method, il)) continue;
                    if (Creates(method))
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Call, module.ImportReference(engine.GetType("SimGame.Engine.Body").Methods.Single(m => m.Name == "Ensure")));
                    }
                    il.Emit(OpCodes.Ldc_I4, missing.Count);
                    il.Emit(OpCodes.Call, module.ImportReference(hit));
                    missing.Add(type.FullName + "." + method.Name);
                    Empty(module, method, body, il);
                }
                problems.AddRange(ours.Select(m => $"{type.FullName}: nothing to replace for {Key(m)}"));
            }
            module.Write(Path.Combine(output, Path.GetFileName(file)));
        }
        problems.AddRange(stubs.Keys.Select(name => "unknown Unity type " + name));
        if (problems.Count > 0)
        {
            Console.Error.WriteLine(string.Join("\n", problems));
            return 1;
        }
        File.WriteAllLines(Path.Combine(output, "missing.txt"), missing);
        Hasten(managed, engine, output);
        Console.WriteLine($"{linked} calls of the engine are replaced, {missing.Count} return nothing");
        return 0;
    }

    // Harmony ищет цель каждого вызова перебором всех методов класса и у каждого сначала разбирает тип с его параметрами, а имя
    // сравнивает последним. В копии имя идёт первым: ответ тот же, а накладывание патчей мода вдвое быстрее
    private static void Hasten(string managed, ModuleDefinition engine, string output)
    {
        using var module = ModuleDefinition.ReadModule(Path.Combine(managed, "0Harmony.dll"), Reader(managed));
        TypeDefinition Cecil(string name) => module.GetType("Mono.Cecil." + name) ?? throw new InvalidOperationException("no Mono.Cecil." + name + " in Harmony");
        var same = module.GetType("MonoMod.Utils.Extensions").Methods.Single(m => m.Name == "Is" && m.Parameters[0].ParameterType.Name == "MemberReference" && m.Parameters[1].ParameterType.Name == "MemberInfo");
        var infoName = module.GetTypeReferences().Single(t => t.FullName == "System.Reflection.MemberInfo").Resolve().Properties.Single(p => p.Name == "Name").GetMethod;
        var equal = module.TypeSystem.String.Resolve().Methods.Single(m => m.Name == "op_Inequality");
        var il = same.Body.GetILProcessor();
        var first = same.Body.Instructions[0];
        void Add(Instruction line) => il.InsertBefore(first, line);
        foreach (var skip in new[] { null, Cecil("GenericParameter"), Cecil("TypeSpecification"), Cecil("GenericInstanceMethod") })
        {
            // пустая ссылка, параметр и составной тип именем не сравниваются: им прежний путь
            Add(il.Create(OpCodes.Ldarg_0));
            if (skip != null) Add(il.Create(OpCodes.Isinst, skip));
            Add(il.Create(skip == null ? OpCodes.Brfalse : OpCodes.Brtrue, first));
        }
        Add(il.Create(OpCodes.Ldarg_0));
        Add(il.Create(OpCodes.Callvirt, Cecil("MemberReference").Properties.Single(p => p.Name == "Name").GetMethod));
        Add(il.Create(OpCodes.Ldarg_1));
        Add(il.Create(OpCodes.Callvirt, module.ImportReference(infoName)));
        Add(il.Create(OpCodes.Call, module.ImportReference(equal)));
        Add(il.Create(OpCodes.Brfalse, first));
        Add(il.Create(OpCodes.Ldc_I4_0));
        Add(il.Create(OpCodes.Ret));

        var byName = module.GetType("HarmonyLib.AccessTools").Methods.Single(m => m.Name == "TypeByName");
        il = byName.Body.GetILProcessor();
        first = byName.Body.Instructions[0];
        byName.Body.SimplifyMacros();
        var found = new VariableDefinition(module.ImportReference(module.TypeSystem.Object.Resolve().Module.GetType("System.Type")));
        byName.Body.Variables.Add(found);
        Add(il.Create(OpCodes.Ldarg_0));
        Add(il.Create(OpCodes.Call, module.ImportReference(engine.GetType("SimGame.Engine.Quick").Methods.Single(m => m.Name == "TypeByName"))));
        Add(il.Create(OpCodes.Stloc, found));
        Add(il.Create(OpCodes.Ldloc, found));
        Add(il.Create(OpCodes.Brfalse, first));
        Add(il.Create(OpCodes.Ldloc, found));
        Add(il.Create(OpCodes.Ret));
        byName.Body.OptimizeMacros();

        // Уходя из мира, игра снимает все правки Harmony без разбора. Правки самого симулятора остаются: накладывать их на каждый
        // мир заново стоило пятой доли секунды работы на сторону
        var owner = module.GetType("HarmonyLib.Patch").Fields.Single(f => f.Name == "owner");
        var equals = module.TypeSystem.String.Resolve().Methods.Single(m => m.Name == "op_Equality");
        var checks = module.GetType("HarmonyLib.Harmony").NestedTypes.SelectMany(t => t.Methods).Concat(module.GetType("HarmonyLib.Harmony").Methods)
            .Where(m => m.Name.StartsWith("<UnpatchAll>", StringComparison.Ordinal) && m.ReturnType.MetadataType == MetadataType.Boolean).ToList();
        if (checks.Count != 1) throw new InvalidOperationException("Harmony unpatches in a new way: " + string.Join(", ", checks.Select(m => m.FullName)));
        il = checks[0].Body.GetILProcessor();
        first = checks[0].Body.Instructions[0];
        Add(il.Create(OpCodes.Ldarg, checks[0].Parameters.Single(p => p.ParameterType.Name == "Patch")));
        Add(il.Create(OpCodes.Ldfld, owner));
        Add(il.Create(OpCodes.Ldstr, "simgame.silence"));
        Add(il.Create(OpCodes.Call, module.ImportReference(equals)));
        Add(il.Create(OpCodes.Brfalse, first));
        Add(il.Create(OpCodes.Ldc_I4_0));
        Add(il.Create(OpCodes.Ret));
        module.Write(Path.Combine(output, "0Harmony.dll"));
    }

    private static void Call(ModuleDefinition module, MethodDefinition method, MethodDefinition mine, ILProcessor il)
    {
        int count = method.Parameters.Count + (method.IsStatic ? 0 : 1);
        for (int i = 0; i < count; i++)
        {
            if (!method.IsStatic && i == 0) il.Emit(OpCodes.Ldarg_0);
            else il.Emit(OpCodes.Ldarg, method.Parameters[method.IsStatic ? i : i - 1]);
        }
        if (!method.IsStatic && method.DeclaringType.IsValueType) il.Emit(OpCodes.Nop);
        var target = module.ImportReference(mine);
        if (method.HasGenericParameters)
        {
            var generic = new GenericInstanceMethod(target);
            foreach (var parameter in method.GenericParameters) generic.GenericArguments.Add(parameter);
            target = generic;
        }
        il.Emit(OpCodes.Call, target);
        il.Emit(OpCodes.Ret);
    }

    // Пара get_X/set_X без нашей замены просто хранит значение: что записали, то и прочли
    private static bool Remember(ModuleDefinition module, ModuleDefinition engine, MethodDefinition method, ILProcessor il)
    {
        bool get = method.Name.StartsWith("get_", StringComparison.Ordinal), set = method.Name.StartsWith("set_", StringComparison.Ordinal);
        if (!get && !set || !method.IsStatic) return false;
        string other = (get ? "set_" : "get_") + method.Name.Substring(4);
        if (!method.DeclaringType.Methods.Any(m => m.Name == other)) return false;
        bool own = method.Parameters.Count > 0 && method.Parameters[0].Name == "_unity_self";
        int at = own ? 1 : 0;
        bool byOut = get && method.ReturnType.MetadataType == MetadataType.Void;
        if (method.Parameters.Count != at + (get && !byOut ? 0 : 1)) return false;
        var type = get && !byOut ? method.ReturnType : method.Parameters[at].ParameterType;
        bool byRef = type.IsByReference;
        if (type is ByReferenceType reference) type = reference.ElementType;
        if (type.FullName.Contains("Wrapper") || type is ArrayType) return false;
        var call = new GenericInstanceMethod(module.ImportReference(engine.GetType("SimGame.Engine.Memory").Methods.Single(m => m.Name == (get ? "Get" : "Set"))));
        call.GenericArguments.Add(type);
        if (byOut) il.Emit(OpCodes.Ldarg, method.Parameters[at]);
        if (own) il.Emit(OpCodes.Ldarg_0);
        else
        {
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Conv_I);
        }
        il.Emit(OpCodes.Ldstr, method.DeclaringType.FullName + "." + method.Name.Substring(4));
        if (set)
        {
            il.Emit(OpCodes.Ldarg, method.Parameters[at]);
            if (byRef) il.Emit(OpCodes.Ldobj, type);
        }
        il.Emit(OpCodes.Call, call);
        if (byOut) il.Emit(OpCodes.Stobj, type);
        il.Emit(OpCodes.Ret);
        return true;
    }

    // Сам объект, а не его адрес, движку передают только из конструктора
    private static bool Creates(MethodDefinition method)
    {
        if (!method.IsStatic || method.Parameters.Count == 0) return false;
        var type = method.Parameters[0].ParameterType;
        if (type.IsValueType || type.IsByReference || type is ArrayType) return false;
        for (var at = type.Resolve(); at != null; at = at.BaseType?.Resolve()) if (at.FullName == "UnityEngine.Object") return true;
        return false;
    }

    // Вызов X_Injected отдаёт адрес, а обёртка X делает из него объект. Если и обёртка отдаёт адрес, это не объект Unity
    private static bool IsBuffer(MethodDefinition method)
    {
        const string suffix = "_Injected";
        if (!method.Name.EndsWith(suffix, StringComparison.Ordinal)) return true;
        string wrapper = method.Name.Substring(0, method.Name.Length - suffix.Length);
        return method.DeclaringType.Methods.Any(m => m.Name == wrapper && m.ReturnType.MetadataType == MetadataType.IntPtr);
    }

    private static void Empty(ModuleDefinition module, MethodDefinition method, MethodBody body, ILProcessor il)
    {
        var type = method.ReturnType;
        if (type.MetadataType == MetadataType.Void)
        {
        }
        else if (type.MetadataType == MetadataType.String)
        {
            il.Emit(OpCodes.Ldstr, "");
        }
        else if (type.MetadataType == MetadataType.IntPtr && IsBuffer(method))
        {
            // адрес буфера видеокарты: ноль игра приняла бы за освобождённый
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Conv_I);
        }
        else if (type is ArrayType { Rank: 1 } array)
        {
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Newarr, array.ElementType);
        }
        else if (type.IsPointer || type.IsByReference)
        {
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Conv_U);
        }
        else if (type.IsValueType || type.IsGenericParameter)
        {
            var local = new VariableDefinition(type);
            body.Variables.Add(local);
            body.InitLocals = true;
            il.Emit(OpCodes.Ldloc, local);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }
        il.Emit(OpCodes.Ret);
    }
}
