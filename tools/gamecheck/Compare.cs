// Сравнение того, что нужно моду, между двумя снимками.
internal enum Level { Broken, Check, Know }

internal sealed class Finding
{
	public Level Level;
	public string Member;
	public string What;
	public string[] Users;
	public string[] CallsAdded = Array.Empty<string>();
	public string[] CallsRemoved = Array.Empty<string>();
}

internal static class Compare
{
	/// <summary>Типы, без которых зависимости не проверить: названные и те наследники, где нашлось имя.</summary>
	public static HashSet<string> Types(IEnumerable<Dep> deps, params GameAssemblies[] games)
	{
		var types = deps.Where(d => d.Type != null).Select(d => d.Type).ToHashSet();
		foreach (var dep in deps.Where(d => d.Type != null && d.Kind != DepKind.Type))
		{
			foreach (var game in games.Where(g => g != null))
			{
				var current = game.Types.GetValueOrDefault(dep.Type);
				while (current != null && !Has(current))
				{
					current = current.BaseType == null ? null : game.Types.GetValueOrDefault(Names.Of(current.BaseType.GetElementType()));
				}
				if (current == null)
				{
					types.UnionWith(game.Derived(dep.Type).Where(Has).Select(Names.Of));
				}
			}

			bool Has(Mono.Cecil.TypeDefinition type) => type.Methods.Any(m => m.Name == dep.Name || m.Name == "get_" + dep.Name)
				|| type.Fields.Any(f => f.Name == dep.Name) || type.NestedTypes.Any(n => n.Name == dep.Name)
				|| type.Events.Any(e => e.Name == dep.Name);
		}
		return types;
	}

	private sealed class Found
	{
		public GameType Owner;
		public List<GameMethod> Methods = new();
		public GameField Field;
		public bool Nested;
		public bool Any => Methods.Count > 0 || Field != null || Nested;
	}

	private static Found Own(Snapshot snapshot, GameType type, Dep dep)
	{
		var found = new Found { Owner = type };
		if (dep.Kind is DepKind.Field or DepKind.Member)
		{
			type.Fields.TryGetValue(dep.Name, out found.Field);
		}
		if (dep.Kind is DepKind.Method or DepKind.Member)
		{
			found.Methods.AddRange(type.Methods.Where(m => m.Name == dep.Name));
		}
		if (dep.Kind is DepKind.Property or DepKind.Member)
		{
			found.Methods.AddRange(type.Methods.Where(m => m.Name == "get_" + dep.Name || m.Name == "set_" + dep.Name));
		}
		found.Nested = dep.Kind == DepKind.Member && snapshot.Types.ContainsKey(type.Name + "/" + dep.Name);
		return found;
	}

	/// <summary>Где объявлен член: сам тип и его базы. Наследники годятся, только если тип мод берёт у объекта
	/// (obj.GetType()) или не известен вовсе: прямой вызов, патч и поиск у typeof(X) к наследнику не попадут.</summary>
	private static List<Found> Locate(Snapshot snapshot, Dep dep)
	{
		var result = snapshot.Chain(dep.Type).Select(t => Own(snapshot, t, dep)).Where(f => f.Any).Take(1).ToList();
		if (result.Count == 0 && (dep.Type == null || dep.Runtime))
		{
			result = snapshot.Types.Values
				.Where(t => dep.Type == null || snapshot.Chain(t.Name).Any(b => b.Name == dep.Type))
				.Select(t => Own(snapshot, t, dep)).Where(f => f.Any).OrderBy(f => f.Owner.Name, StringComparer.Ordinal).ToList();
		}
		return result;
	}

	public static List<Finding> Run(IEnumerable<Dep> deps, Snapshot old, Snapshot now, SortedSet<string> notes)
	{
		var findings = new List<Finding>();
		void Report(Level level, Dep dep, string member, string what, IEnumerable<string> added = null, IEnumerable<string> removed = null)
		{
			findings.Add(new Finding
			{
				Level = level, Member = member, What = what, Users = dep.Users.ToArray(),
				CallsAdded = added?.ToArray() ?? Array.Empty<string>(), CallsRemoved = removed?.ToArray() ?? Array.Empty<string>()
			});
		}

		foreach (var dep in deps.OrderBy(d => d.Id, StringComparer.Ordinal))
		{
			if (dep.Kind == DepKind.Type)
			{
				var was = old.Types.GetValueOrDefault(dep.Type);
				var is_ = now.Types.GetValueOrDefault(dep.Type);
				if (is_ == null)
				{
					if (was == null && dep.Reflection)
					{
						notes.Add($"тип {dep.Type} ({string.Join(", ", dep.Users)}) не найден ни в старой, ни в новой версии");
					}
					else
					{
						Report(Level.Broken, dep, dep.Type, "типа больше нет");
					}
				}
				else if (was != null)
				{
					Kind(dep, was, is_);
				}
				continue;
			}

			// Ссылка из IL на конкретную перегрузку или цель патча с типами параметров
			var before = Locate(old, dep);
			var after = Locate(now, dep);
			if (after.Count == 0)
			{
				if (before.Count == 0 && dep.Reflection)
				{
					notes.Add($"имя {dep.Title} ({string.Join(", ", dep.Users)}) не найдено ни в старой, ни в новой версии");
				}
				else
				{
					Report(Level.Broken, dep, dep.Title, before.Count == 0 ? "нет ни в старой, ни в новой версии" : "больше нет");
				}
				continue;
			}
			if (dep.Type == null)
			{
				var lost = before.Select(f => f.Owner.Name).Except(after.Select(f => f.Owner.Name)).ToList();
				if (lost.Count > 0)
				{
					Report(Level.Check, dep, dep.Title, "имя пропало в типах (тип мод узнаёт только при работе): " + string.Join(", ", lost));
				}
				continue;
			}
			if (before.Count == 0)
			{
				notes.Add($"{dep.Title}: нет в старой версии, сравнить не с чем");
			}
			if (dep.Runtime)
			{
				var lost = before.Select(f => f.Owner.Name).Where(o => !now.Chain(o).Any(t => after.Any(f => f.Owner == t))).ToList();
				if (lost.Count > 0)
				{
					Report(Level.Check, dep, dep.Title, "пропало у части наследников (тип мод узнаёт только при работе): " + string.Join(", ", lost));
				}
			}
			foreach (var current in after)
			{
				var previous = before.FirstOrDefault(f => f.Owner.Name == current.Owner.Name) ?? (before.Count == 1 ? before[0] : null);
				Member(dep, previous, current);
			}
		}
		Enums(deps, old, now, findings);
		return findings.GroupBy(f => f.Level + "|" + f.Member + "|" + f.What).Select(g =>
		{
			var first = g.First();
			first.Users = g.SelectMany(f => f.Users).Distinct().OrderBy(u => u, StringComparer.Ordinal).ToArray();
			return first;
		}).OrderBy(f => f.Level).ThenBy(f => f.Member, StringComparer.Ordinal).ToList();

		void Kind(Dep dep, GameType was, GameType is_)
		{
			if (was.Kind != is_.Kind)
			{
				Report(Level.Broken, dep, dep.Type, $"был {was.Kind}, стал {is_.Kind}");
			}
			else if (was.Base != is_.Base)
			{
				Report(Level.Check, dep, dep.Type, $"другой базовый тип: {was.Base} → {is_.Base}");
			}
		}

		// Ломают только другой результат и переход между static и обычным методом. Имена параметров нужны
		// лишь патчам (их проверяет Member), а virtual важен патчу: переопределённый метод он не увидит
		void Changed(Dep dep, string name, GameMethod was, GameMethod current)
		{
			var what = $"«{was.Signature}» → «{current.Signature}»";
			if (was.Return != current.Return || was.IsStatic != current.IsStatic)
			{
				Report(Level.Broken, dep, name, "сигнатура изменилась: " + what);
			}
			else if (was.Modifiers != current.Modifiers)
			{
				Report(dep.Patched ? Level.Check : Level.Know, dep, name, "изменился virtual: " + what);
			}
			else if (dep.Wanted.All(current.Params.Contains))
			{
				Report(Level.Know, dep, name, "переименованы параметры: " + what);
			}
		}

		void Member(Dep dep, Found was, Found current)
		{
			var owner = current.Owner.Name;
			if (current.Field != null)
			{
				var field = current.Field;
				var name = owner + "::" + field.Name;
				if (dep.Return != null && dep.Return != field.Type)
				{
					Report(Level.Broken, dep, name, $"мод ждёт тип поля {dep.Return}, в игре {field.Type}");
				}
				else if (was?.Field != null && (was.Field.Type != field.Type || was.Field.Modifiers != field.Modifiers))
				{
					Report(Level.Broken, dep, name, $"поле изменилось: {was.Field.Modifiers} {was.Field.Type} → {field.Modifiers} {field.Type}");
				}
				else if (was?.Field != null && was.Field.Const != field.Const)
				{
					Report(Level.Check, dep, name, $"значение константы: {was.Field.Const} → {field.Const}");
				}
			}

			bool Matches(GameMethod m) => dep.Params == null || m.Types.SequenceEqual(dep.Params)
				&& (dep.Return == null || m.Return == dep.Return) && (dep.Arity < 0 || m.Arity == dep.Arity);
			var wanted = current.Methods.Where(Matches).ToList();
			var had = was?.Methods.Where(Matches).ToList() ?? new List<GameMethod>();
			// Перегрузку, которую звал мод, убрали или переделали
			if (current.Methods.Count > 0 && wanted.Count == 0)
			{
				Report(Level.Broken, dep, owner + "::" + dep.Name, "сигнатура изменилась: "
					+ (had.Count > 0 ? "было «" + had[0].Signature + "», " : "") + "стало «"
					+ string.Join("», «", current.Methods.Select(m => m.Signature)) + "»");
				return;
			}
			if ((dep.Patched || dep.Reflection) && dep.Params == null && wanted.Count > 1 && had.Count == 1)
			{
				Report(Level.Broken, dep, owner + "::" + dep.Name, "перегрузок стало несколько, а мод ищет без типов параметров: выбрать будет нельзя");
			}
			foreach (var gone in had.Where(o => wanted.All(m => m.Key != o.Key)))
			{
				Report(Level.Broken, dep, owner + "::" + gone.Key, "сигнатура изменилась: было «" + gone.Signature + "», стало «"
					+ string.Join("», «", current.Methods.Select(m => m.Signature)) + "»");
			}
			foreach (var method in wanted)
			{
				var name = owner + "::" + method.Key;
				foreach (var parameter in dep.Wanted.Where(p => !method.Params.Contains(p)))
				{
					Report(Level.Broken, dep, name, $"патч берёт параметр «{parameter}», такого нет: «{method.Signature}»");
				}
				var same = had.FirstOrDefault(m => m.Key == method.Key);
				if (same == null)
				{
					continue;
				}
				if (same.Signature != method.Signature)
				{
					Changed(dep, name, same, method);
				}
				if (same.Hash != method.Hash)
				{
					Report(dep.Patched ? Level.Check : Level.Know, dep, name, dep.Patched ? "изменилось тело метода с патчем" : "изменилось тело",
						method.Calls.Except(same.Calls), same.Calls.Except(method.Calls));
				}
			}
		}
	}

	// Значения enum вшиты в код мода при сборке, поэтому сверяются у всех перечислений, которые мод называет
	private static void Enums(IEnumerable<Dep> deps, Snapshot old, Snapshot now, List<Finding> findings)
	{
		foreach (var group in deps.Where(d => d.Type != null).GroupBy(d => d.Type))
		{
			if (!old.Types.TryGetValue(group.Key, out var was) || !now.Types.TryGetValue(group.Key, out var is_) || was.Kind != "enum" || is_.Kind != "enum")
			{
				continue;
			}
			var users = group.SelectMany(d => d.Users).Distinct().ToArray();
			var changed = was.Fields.Values.Where(f => f.Const.Length > 0 && (!is_.Fields.TryGetValue(f.Name, out var n) || n.Const != f.Const))
				.Select(f => f.Name + "=" + f.Const + (is_.Fields.TryGetValue(f.Name, out var n) ? "→" + n.Const : " убрано")).ToList();
			var added = is_.Fields.Values.Where(f => f.Const.Length > 0 && !was.Fields.ContainsKey(f.Name)).Select(f => f.Name + "=" + f.Const).ToList();
			if (changed.Count > 0)
			{
				findings.Add(new Finding { Level = Level.Broken, Member = group.Key, Users = users, What = "значения enum изменились: " + string.Join(", ", changed) });
			}
			if (added.Count > 0)
			{
				findings.Add(new Finding { Level = Level.Check, Member = group.Key, Users = users, What = "новые значения enum: " + string.Join(", ", added) });
			}
		}
	}
}
