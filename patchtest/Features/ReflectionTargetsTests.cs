using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using VoxelTycoonMP;

namespace PatchTest;

// Каждый член игры, который мод ищет по имени, обязан существовать в игре этой линии сборки: компилятор
// такие обращения не проверяет, и общий для 0.89 и 0.90 код молча терял бы поле или метод.
// Разбирается IL собранного мода: typeof(X) + "имя" + вызов поиска, а также FieldRefAccess<X, F>("имя").
internal static class ReflectionTargetsTests
{
	private const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public
		| BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

	private static readonly HashSet<string> Lookups = new()
	{
		"Field", "Method", "Property", "DeclaredField", "DeclaredMethod", "DeclaredProperty", "PropertyGetter",
		"PropertySetter", "DeclaredPropertyGetter", "DeclaredPropertySetter", "FieldRefAccess", "StaticFieldRefAccess",
		"GetField", "GetMethod", "GetProperty", "GetEvent"
	};

	// Поиски, которым в этой линии позволено не найти: "Тип.имя" -> почему это не ошибка
	private static readonly Dictionary<string, string> Optional = new()
	{
#if GAME_089
		// переездов в 0.89 нет: LevelCrossings.Bound == false, надбавка и возврат за них нулевые
		["Track.CrossingSection"] = "переезды",
		["RoadManager.Crossings"] = "переезды",
		["Train.WarnCrossings"] = "переезды",
		["RemoveHelper.AddCrossingRefund"] = "переезды",
		// платного взрыва в 0.89 нет: расчёт плана вызывается только для сообщения от его патча
		["TNTTool._additionalCrossingRoads"] = "платный TNT",
		["TNTTool.CollectRemovalTargetsAndGetPrice(Xyz)"] = "платный TNT",
		// воды в 0.89 нет: операцию затопления никто не присылает
		["WorldManager._waterFill"] = "вода"
#endif
	};

	public static int Run()
	{
		Console.WriteLine("== REFLECTION TARGETS: члены игры, которые мод ищет по имени ==");
		var mod = typeof(ModEntry).Assembly;
		// тесты обязаны идти на той игре, под которую собраны: соседняя линия молча дала бы ложный успех
		bool popupMenu = typeof(VoxelTycoon.Company).Assembly.GetType("VoxelTycoon.Game.UI.InGameMenuPopup") != null;
#if GAME_089
		bool rightGame = popupMenu;
#else
		bool rightGame = !popupMenu;
#endif
		if (!rightGame)
		{
			Console.WriteLine("  FAIL  тесты загрузили игру другой линии");
			return 1;
		}
		var missing = new SortedSet<string>();
		var seen = new HashSet<string>();
		int unread = 0;
		foreach (var type in mod.GetTypes())
		{
			var methods = type.GetMethods(Declared).Cast<MethodBase>().Concat(type.GetConstructors(Declared));
			foreach (var method in methods)
			{
				// у абстрактных и у методов делегатов тела нет
				if (method.IsAbstract || (method.GetMethodImplementationFlags() & MethodImplAttributes.Runtime) != 0)
				{
					continue;
				}
				List<KeyValuePair<OpCode, object>> il;
				try
				{
					il = PatchProcessor.ReadMethodBody(method).ToList();
				}
				catch (Exception)
				{
					unread++;
					continue;
				}
				Scan(il, mod, seen, missing);
			}
		}
		int failures = 0;
		foreach (var key in missing)
		{
			if (Optional.ContainsKey(key))
			{
				continue;
			}
			Console.WriteLine("  FAIL  нет в игре: " + key);
			failures++;
		}
		Console.WriteLine($"  проверено имён: {seen.Count}, методов не разобрано: {unread}");
		failures += CheckPatchTargets();
		// пустой результат разбора значил бы, что проверка ничего не проверяет
		if (seen.Count < 50)
		{
			Console.WriteLine("  FAIL  разбор IL нашёл слишком мало обращений по имени");
			failures++;
		}
		Console.WriteLine(failures == 0 ? "  PASS  все найденные по имени члены игры есть" : $"  FAIL  не найдено: {failures}");
		return failures == 0 ? 0 : 1;
	}

	// Каждый класс из PatchClasses обязан найти свою цель в игре этой линии (с учётом типов аргументов), а имена
	// параметров патча — совпасть с именами параметров цели: по ним Harmony их и связывает.
	private static int CheckPatchTargets()
	{
		int failures = 0, targets = 0, checkedCount = 0;
		foreach (var patchClass in ModEntry.PatchClasses)
		{
			var ofClass = HarmonyMethodExtensions.GetFromType(patchClass);
			var targetMethod = patchClass.GetMethod("TargetMethod", Declared);
			var targetMethods = patchClass.GetMethod("TargetMethods", Declared);
			foreach (var patch in patchClass.GetMethods(Declared))
			{
				string kind = patch.Name;
				bool transpiler = kind == "Transpiler" || patch.GetCustomAttributes().Any(a => a is HarmonyTranspiler);
				if (!transpiler && kind != "Prefix" && kind != "Postfix" && kind != "Finalizer"
					&& !patch.GetCustomAttributes().Any(a => a is HarmonyPrefix || a is HarmonyPostfix || a is HarmonyFinalizer))
				{
					continue;
				}
				var info = HarmonyMethod.Merge(ofClass.Concat(HarmonyMethodExtensions.GetFromMethod(patch)).ToList());
				List<MethodBase> found;
				try
				{
					found = targetMethods != null ? ((IEnumerable<MethodBase>)targetMethods.Invoke(null, null)).ToList()
						: new List<MethodBase> { targetMethod != null ? (MethodBase)targetMethod.Invoke(null, null) : Target(info) };
				}
				catch (Exception ex)
				{
					Console.WriteLine($"  FAIL  {patchClass.Name}: цель не определена: {(ex.InnerException ?? ex).Message}");
					failures++;
					continue;
				}
				if (found.Count == 0 || found.Contains(null))
				{
					Console.WriteLine($"  FAIL  {patchClass.Name}: нет цели {info.declaringType?.Name}.{info.methodName}");
					failures++;
					continue;
				}
				targets++;
				if (transpiler)
				{
					continue;
				}
				foreach (var target in found)
				{
					var names = new HashSet<string>(target.GetParameters().Select(p => p.Name));
					foreach (var parameter in patch.GetParameters())
					{
						if (parameter.Name.StartsWith("__", StringComparison.Ordinal))
						{
							continue;
						}
						checkedCount++;
						if (!names.Contains(parameter.Name))
						{
							Console.WriteLine($"  FAIL  {patchClass.Name}.{kind}: у {target.DeclaringType.Name}.{target.Name} нет параметра {parameter.Name}");
							failures++;
						}
					}
				}
			}
		}
		Console.WriteLine($"  проверено патчей: классов {ModEntry.PatchClasses.Length}, целей {targets}, параметров {checkedCount}");
		return failures;
	}

	private static MethodBase Target(HarmonyMethod info)
	{
		if (info.declaringType == null)
		{
			return null;
		}
		switch (info.methodType ?? MethodType.Normal)
		{
			case MethodType.Constructor:
				return AccessTools.DeclaredConstructor(info.declaringType, info.argumentTypes);
			case MethodType.Getter:
				return AccessTools.PropertyGetter(info.declaringType, info.methodName);
			case MethodType.Setter:
				return AccessTools.PropertySetter(info.declaringType, info.methodName);
			case MethodType.Normal:
				if (info.methodName == null)
				{
					return null;
				}
				// перегрузки без явных типов запрещает ядро, поэтому берём первую найденную по имени
				return info.argumentTypes != null
					? AccessTools.Method(info.declaringType, info.methodName, info.argumentTypes)
					: AccessTools.GetDeclaredMethods(info.declaringType).FirstOrDefault(m => m.Name == info.methodName)
						?? AccessTools.Method(info.declaringType, info.methodName);
			default:
				return null;
		}
	}

	private static void Scan(List<KeyValuePair<OpCode, object>> il, Assembly mod, HashSet<string> seen,
		SortedSet<string> missing)
	{
		for (int i = 0; i < il.Count; i++)
		{
			if (il[i].Value is not string name)
			{
				continue;
			}
			// typeof(X), "имя"
			Type target = i >= 2 && il[i - 2].Value is Type token && il[i - 1].Value is MethodBase handle
				&& handle.Name == "GetTypeFromHandle" ? token : null;
			MethodBase lookup = null;
			// типы аргументов искомого метода: new[] { typeof(A), typeof(B) }
			List<Type> arguments = null;
			bool exact = true;
			for (int j = i + 1; j < il.Count && j <= i + 24; j++)
			{
				if (il[j].Value is MethodBase call && Lookups.Contains(call.Name)
					&& (call.DeclaringType == typeof(Type) || call.DeclaringType == typeof(AccessTools)))
				{
					lookup = call;
					break;
				}
				if (il[j].Value is string)
				{
					break;
				}
				if (il[j].Key == OpCodes.Newarr && il[j].Value is Type element && element == typeof(Type))
				{
					arguments = new List<Type>();
				}
				else if (arguments != null && il[j].Value is Type argument)
				{
					arguments.Add(argument);
				}
				else if (il[j].Value is MethodBase helper && helper.Name != "GetTypeFromHandle")
				{
					exact = false;
				}
			}
			if (lookup == null)
			{
				continue;
			}
			if (target == null && lookup.Name.EndsWith("FieldRefAccess", StringComparison.Ordinal) && lookup.IsGenericMethod)
			{
				target = lookup.GetGenericArguments()[0];
			}
			string signature = arguments != null && exact && lookup.Name.EndsWith("Method", StringComparison.Ordinal)
				? "(" + string.Join(",", arguments.Select(a => a.Name)) + ")" : "";
			if (target == null || target.Assembly == mod || !seen.Add(target.FullName + "." + name + signature))
			{
				continue;
			}
			if (!Exists(target, name, signature == "" ? null : arguments))
			{
				missing.Add(target.Name + "." + name + signature);
			}
		}
	}

	private static bool Exists(Type type, string name, List<Type> arguments)
	{
		for (var current = type; current != null; current = current.BaseType)
		{
			if (arguments == null ? current.GetMember(name, Declared).Length > 0
				: current.GetMethods(Declared).Any(m => m.Name == name
					&& m.GetParameters().Select(p => p.ParameterType).SequenceEqual(arguments)))
			{
				return true;
			}
		}
		return false;
	}
}
