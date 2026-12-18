using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Ссылки на сущности игры (машина, здание, предмет) в виде текста и обратно.
/// Кодек сам их не знает: реализацию даёт игровая часть, тесты подставляют свою.</summary>
internal interface IEntityRefs
{
	bool IsEntityType(Type type);

	bool TryEncode(object value, out string text);

	bool TryDecode(Type type, string text, out object value);
}

/// <summary>Снимок и применение полей объекта мода через отражение, без знания его кода.
/// Снимок — плоский словарь «путь → значение»: простые значения, перечисления, строки, структуры из
/// простых полей, массивы/списки/словари/множества таких значений, вложенные классы той же сборки,
/// ссылки на сущности игры. Остальное (делегаты, объекты Unity, потоки…) пропускается.
/// Хост снимает, шлёт изменившиеся записи, гость применяет к объекту тем же обходом.</summary>
internal static class ModFieldCodec
{
	public const int MaxDepth = 5;

	public const int MaxEntries = 4000;

	private const BindingFlags InstanceFields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

	private const BindingFlags StaticFields = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

	public const string Null = "~";

	// Error о нарушении порядка маркеров «#n» — раз за сессию (см. EnsureMarkerOrder):
	// без троттлинга повторял бы каждый тик съёмки, как F7 в ModFieldSync
	private static bool _markerOrderErrorOnce;

	// ---------------------------------------------------------------- снимок

	/// <summary>Снимок экземпляра: пути вида «M0.поле», «M0.список[2]», «M0.словарь{ключ}».
	/// Порядок перечисления результата нагружен протоколом: маркер «path#n» обязан идти
	/// раньше записей своих элементов — ModFieldSync.Send режет чанки в этом порядке
	/// (проверяется на выходе — EnsureMarkerOrder); из словаря нельзя удалять записи.</summary>
	public static Dictionary<string, string> Capture(object root, string rootName, IEntityRefs refs)
	{
		var output = new Dictionary<string, string>(StringComparer.Ordinal);
		if (root == null)
		{
			return output;
		}
		var context = new Context { Output = output, Refs = refs, Assembly = root.GetType().Assembly };
		WalkObject(context, rootName, root, root.GetType(), 0);
		return EnsureMarkerOrder(output);
	}

	/// <summary>Снимок статических полей перечисленных типов сборки мода (пути «S:Тип.поле…»).
	/// Порядок перечисления нагружен протоколом так же, как у Capture (EnsureMarkerOrder).</summary>
	public static Dictionary<string, string> CaptureStatics(IEnumerable<Type> types, IEntityRefs refs)
	{
		var output = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var type in types)
		{
			var context = new Context { Output = output, Refs = refs, Assembly = type.Assembly };
			foreach (var field in StaticFieldsOf(type))
			{
				if (output.Count >= MaxEntries)
				{
					return output;
				}
				WalkValue(context, $"S:{Esc(type.FullName)}.{Esc(field.Name)}", SafeGet(field, null), field.FieldType, 1);
			}
		}
		return EnsureMarkerOrder(output);
	}

	// Порядок перечисления снимка задаёт порядок чанков ModFieldSync.Send, а семантика
	// маркера «path#n» — полная перестройка с Clear() — требует, чтобы маркер доехал
	// гостю НЕ ПОЗЖЕ своих записей: «#n» в позднем чанке применялся бы после записей
	// ранних чанков и стирал бы их Clear'ом. Обход кодека вставляет маркер в Output
	// раньше записей, а Dictionary без удалений перечисляется в порядке вставки —
	// но это поведение не гарантировано контрактом и ломается уже одним удалением
	// из Output (F8). Поэтому порядок дополнительно проверяется на выходе кодека:
	// при нарушении снимок пересобирается в порядковой сортировке ключей — «#» меньше
	// любого разделителя «.»/«<»/«[»/«{», так что маркер встаёт раньше своих записей
	// при любом содержимом, — а нарушение логируется один раз за сессию, не молча
	private static Dictionary<string, string> EnsureMarkerOrder(Dictionary<string, string> output)
	{
		var seen = new HashSet<string>(StringComparer.Ordinal);
		foreach (var key in output.Keys)
		{
			// «{», «[», «<» в готовом пути бывают только коллекционным синтаксисом:
			// Esc экранирует эти символы в именах полей и текстах элементов
			for (int i = 0; i < key.Length; i++)
			{
				char c = key[i];
				if (c != '{' && c != '[' && c != '<')
				{
					continue;
				}
				string marker = key.Substring(0, i) + "#n";
				if (output.ContainsKey(marker) && !seen.Contains(marker))
				{
					return RebuildOrdered(output);
				}
			}
			if (key.EndsWith("#n", StringComparison.Ordinal))
			{
				seen.Add(key);
			}
		}
		return output;
	}

	// Аварийная пересборка снимка при нарушении порядка маркеров «#n» (F8): сортировка
	// ключей порядково, вставка в свежий словарь — только добавления
	private static Dictionary<string, string> RebuildOrdered(Dictionary<string, string> output)
	{
		if (!_markerOrderErrorOnce)
		{
			_markerOrderErrorOnce = true;
			MpLog.Error("MOD-FIELDS: маркер «#n» перечисляется после своих записей (удаление из снимка или порядок перечисления словаря) — снимок пересобран сортировкой ключей");
		}
		var keys = new List<string>(output.Keys);
		keys.Sort((a, b) => string.CompareOrdinal(a, b));
		var sorted = new Dictionary<string, string>(output.Count, StringComparer.Ordinal);
		foreach (string key in keys)
		{
			sorted[key] = output[key];
		}
		return sorted;
	}

	private static IEnumerable<FieldInfo> StaticFieldsOf(Type type)
	{
		foreach (var field in type.GetFields(StaticFields))
		{
			if (field.IsLiteral || field.FieldType.IsPointer || field.Name.StartsWith("<>", StringComparison.Ordinal))
			{
				continue;
			}
			// неизменяемое простое значение не меняется, незачем его слать
			if (field.IsInitOnly && IsLeaf(field.FieldType))
			{
				continue;
			}
			yield return field;
		}
	}

	private sealed class Context
	{
		public Dictionary<string, string> Output;

		public IEntityRefs Refs;

		public Assembly Assembly;

		public readonly HashSet<object> Visited = new(ReferenceComparer.Instance);
	}

	private sealed class ReferenceComparer : IEqualityComparer<object>
	{
		public static readonly ReferenceComparer Instance = new();

		public new bool Equals(object x, object y)
		{
			return ReferenceEquals(x, y);
		}

		public int GetHashCode(object value)
		{
			return RuntimeHelpers.GetHashCode(value);
		}
	}

	private static void WalkObject(Context context, string path, object value, Type declaredType, int depth)
	{
		foreach (var field in FieldsOf(value.GetType()))
		{
			if (context.Output.Count >= MaxEntries)
			{
				return;
			}
			// readonly-простое поле класса никогда не применяется у гостя
			// (Applier.ApplyObject пропускает initonly-листья) — не снимаем его:
			// запись была бы мёртвым трафиком и навсегда оседала в _sent; поля
			// структур применяются через боксированную копию и снимаются как раньше (F6)
			if (field.IsInitOnly && IsLeaf(field.FieldType) && !value.GetType().IsValueType)
			{
				continue;
			}
			WalkValue(context, $"{path}.{Esc(field.Name)}", SafeGet(field, value), field.FieldType, depth + 1);
		}
	}

	private static IEnumerable<FieldInfo> FieldsOf(Type type)
	{
		var seen = new List<FieldInfo>();
		// имена, уже занятые более производными уровнями иерархии: обход идёт
		// от наследника к базе, первое вхождение имени — самое производное объявление
		var names = new HashSet<string>(StringComparer.Ordinal);
		for (var current = type; current != null && current != typeof(object); current = current.BaseType)
		{
			// обрыв иерархии на BCL-базах: ровно «System» и «System.*», а не любое
			// пространство с этим префиксом («Systematic…») — поля таких баз молча
			// не снимались и не применялись (F7)
			var ns = current.Namespace;
			if (ns == "System" || (ns != null && ns.StartsWith("System.", StringComparison.Ordinal)))
			{
				break;
			}
			foreach (var field in current.GetFields(InstanceFields | BindingFlags.DeclaredOnly))
			{
				// повторное имя в базе (new-поле, одноимённые private-поля уровней,
				// <X>k__BackingField перекрытых авто-свойств) давало бы тот же путь
				// «path.Имя»: в снимок попадало неустойчиво выбранное из двух значений,
				// а Apply вписывал одно значение сразу в оба поля — оставляем производное (F4)
				if (!field.IsLiteral && !field.FieldType.IsPointer && names.Add(field.Name))
				{
					seen.Add(field);
				}
			}
		}
		seen.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
		return seen;
	}

	private static object SafeGet(FieldInfo field, object owner)
	{
		try
		{
			return field.GetValue(owner);
		}
		catch (Exception swallowed)
		{
			// отказ чтения поля виден в журнале (первый случай за сессию), съёмка не роняется
			MpLog.Swallowed("ModFieldCodec.SafeGet", swallowed);
			return null;
		}
	}

	// Перенос одноимённых полей при пересоздании полиморфного слота (F2): дельта
	// ModFieldSync не везёт неизменённые записи полей, общих для старого и нового типа,
	// — без переноса пересоздание затирало бы их значениями по умолчанию. Readonly-поля
	// не переносятся: хост их не снимает (WalkObject), репликация и не обещала
	private static void CopySharedFields(object from, object to)
	{
		foreach (var source in FieldsOf(from.GetType()))
		{
			foreach (var target in FieldsOf(to.GetType()))
			{
				if (target.Name == source.Name && !target.IsInitOnly)
				{
					try
					{
						target.SetValue(to, source.GetValue(from));
					}
					catch (Exception swallowed)
					{
						// отказ переноса одного поля виден в журнале, перенос продолжается
						MpLog.Swallowed("ModFieldCodec.CopySharedFields", swallowed);
					}
				}
			}
		}
	}

	private static void WalkValue(Context context, string path, object value, Type declaredType, int depth)
	{
		if (context.Output.Count >= MaxEntries || depth > MaxDepth || IsSkipped(declaredType))
		{
			return;
		}
		if (value == null)
		{
			// Nullable<T> — тоже value type: без записи «~» сброс nullable-поля в
			// null не попадал в снимок, и гость навсегда оставался со старым значением (M-74)
			if (!declaredType.IsValueType || Nullable.GetUnderlyingType(declaredType) != null)
			{
				context.Output[path] = Null;
			}
			return;
		}
		var type = value.GetType();
		if (IsSkipped(type))
		{
			return;
		}
		if (IsLeaf(type))
		{
			context.Output[path] = EncodeLeaf(value);
			return;
		}
		if (context.Refs != null && context.Refs.IsEntityType(type))
		{
			// отказ TryEncode по контракту IEntityRefs тоже даёт запись-нуль: иначе
			// начало отказа не порождало записей, и гость оставался со старым
			// значением навсегда (M-74). Текущая GameRefs не отказывает ни для одного
			// из трёх видов сущностей — запас на иные реализации интерфейса
			context.Output[path] = context.Refs.TryEncode(value, out string text) ? text : Null;
			return;
		}
		if (type.IsValueType)
		{
			WalkObject(context, path, value, type, depth);
			return;
		}
		if (value is IDictionary dictionary)
		{
			if (!context.Visited.Add(value))
			{
				return;
			}
			// «#n» на госте означает полную перестройку с Clear() и добавление ТОЛЬКО
			// присланных записей, поэтому маркер пишется лишь когда КАЖДАЯ запись
			// словаря реально представлена хотя бы одной записью: ключ leaf И обход
			// значения дал записи (null-значение даёт «~» и считается представленным;
			// значения-Guid/DateTime и другие System-структуры, пустые и полностью
			// пропускаемые значения записей не дают — FieldsOf рвётся на «System»).
			// Непредставимый словарь гость не перестраивает, а мёржит пришедшие
			// leaf-записи поверх своих (ветка без «path#n» в ApplySlot).
			// Записи сначала собираются в буфер: маркер обязан встать в Output РАНЬШЕ
			// них (порядок вставки задаёт порядок чанков в ModFieldSync.Send, «#n» в
			// позднем чанке опустошал бы словарь), а репрезентабельность значения
			// известна только после его обхода
			var staged = new Context
			{
				Output = new Dictionary<string, string>(StringComparer.Ordinal),
				Refs = context.Refs,
				Assembly = context.Assembly
			};
			bool encodable = true;
			foreach (DictionaryEntry entry in dictionary)
			{
				if (entry.Key == null || !IsLeaf(entry.Key.GetType()))
				{
					encodable = false;
					continue;
				}
				int before = staged.Output.Count;
				WalkValue(staged, $"{path}{{{Esc(EncodeLeaf(entry.Key))}}}", entry.Value, entry.Value?.GetType() ?? typeof(object), depth + 1);
				if (staged.Output.Count == before)
				{
					encodable = false;
				}
			}
			// усечённый лимитом набор не может обещать полную перестройку; строгое
			// неравенство резервирует слот под сам маркер (C0 + 1 + S <= MaxEntries):
			// при C0+S == MaxEntries маркер занял бы последний слот, цикл копирования
			// ниже доставил бы не все записи (C0=3999, S=1 — ни одной), а гость по «#n»
			// сделал бы Clear() и потерял ключи навсегда (F033)
			bool fits = context.Output.Count + staged.Output.Count < MaxEntries;
			encodable = encodable && fits;
			if (encodable)
			{
				context.Output[path + "#n"] = dictionary.Count.ToString(CultureInfo.InvariantCulture);
			}
			// при усечении лимитом вложенные маркеры «#n» (свои маркеры вложенных
			// словарей/списков/множеств внутри значений) не копируются: обрыв цикла
			// разрывал бы маркер и его записи, гость по обещанию «#n» сделал бы Clear() +
			// частичный rebuild и потерял ключи; без маркера записи мёржатся поверх (F2)
			foreach (var pair in staged.Output)
			{
				if (context.Output.Count >= MaxEntries)
				{
					break;
				}
				if (!fits && pair.Key.EndsWith("#n", StringComparison.Ordinal))
				{
					continue;
				}
				context.Output[pair.Key] = pair.Value;
			}
			context.Visited.Remove(value);
			return;
		}
		if (type.IsArray || value is IList)
		{
			if (!context.Visited.Add(value))
			{
				return;
			}
			var list = (IList)value;
			// как у словарей: записи элементов сначала собираются в буфер — маркер
			// обязан встать в Output РАНЬШЕ них (порядок вставки задаёт порядок чанков
			// в ModFieldSync.Send), а число записей элементов известно только после
			// обхода. «#n» означает полную перестройку с заменой размера на госте,
			// поэтому маркер пишется лишь когда КАЖДЫЙ элемент реально представлен
			// хотя бы одной записью (null даёт «~» и считается представленным):
			// Guid/DateTime и другие System-структуры, объекты чужих сборок и
			// MonoBehaviour записей не дают — с маркером гость заливал бы список
			// заглушками (default/null) при живых данных хоста; без маркера он мёржит
			// пришедшие записи поверх своих (ApplyListMerge). Усечённый лимитом набор
			// тоже не может обещать перестройку с изменением размера: строгое
			// неравенство резервирует слот под сам маркер (C0 + 1 + S <= MaxEntries) —
			// иначе при C0+S == MaxEntries (крайний случай C0=3999 и непустой список)
			// гость получил бы «#n» без записей элементов и перезаписал бы список
			// заглушками (F033)
			var stagedList = new Context
			{
				Output = new Dictionary<string, string>(StringComparer.Ordinal),
				Refs = context.Refs,
				Assembly = context.Assembly
			};
			bool encodable = true;
			for (int i = 0; i < list.Count; i++)
			{
				int before = stagedList.Output.Count;
				WalkValue(stagedList, $"{path}[{i}]", list[i], list[i]?.GetType() ?? typeof(object), depth + 1);
				if (stagedList.Output.Count == before)
				{
					encodable = false;
				}
			}
			bool fits = context.Output.Count + stagedList.Output.Count < MaxEntries;
			if (encodable && fits)
			{
				context.Output[path + "#n"] = list.Count.ToString(CultureInfo.InvariantCulture);
			}
			// при усечении лимитом вложенные маркеры «#n» (элементы-коллекции) не
			// копируются: обрыв цикла разрывал бы маркер и его записи (F2, как у словарей)
			foreach (var pair in stagedList.Output)
			{
				if (context.Output.Count >= MaxEntries)
				{
					break;
				}
				if (!fits && pair.Key.EndsWith("#n", StringComparison.Ordinal))
				{
					continue;
				}
				context.Output[pair.Key] = pair.Value;
			}
			context.Visited.Remove(value);
			return;
		}
		if (IsSet(type))
		{
			var elements = new List<string>();
			int total = 0;
			foreach (object element in (IEnumerable)value)
			{
				total++;
				if (element != null && IsLeaf(element.GetType()))
				{
					elements.Add(EncodeLeaf(element));
				}
			}
			// как у словарей: «#n» = полная перестройка с Clear() на госте — маркер
			// пишется только когда закодированы ВСЕ элементы, иначе не-leaf элементы
			// (Guid, структуры…) стирались бы у гостя при живых данных хоста; и только
			// когда маркер и все записи элементов помещаются в лимит — строгое
			// неравенство резервирует слот под сам маркер (C0 + 1 + E <= MaxEntries):
			// при C0+E == MaxEntries маркер занял бы последний слот, цикл ниже
			// доставил бы не все элементы (C0=3999 — ни одного), а гость по «#n»
			// сделал бы Clear() и остался с пустым множеством (F033)
			if (elements.Count == total && context.Output.Count + elements.Count < MaxEntries)
			{
				context.Output[path + "#n"] = elements.Count.ToString(CultureInfo.InvariantCulture);
			}
			foreach (string element in elements)
			{
				if (context.Output.Count >= MaxEntries)
				{
					break;
				}
				context.Output[$"{path}<{Esc(element)}>"] = "1";
			}
			return;
		}
		// вложенный класс: только из той же сборки, что мод (чужие типы и игровые объекты не трогаем)
		if (type.Assembly == context.Assembly && context.Visited.Add(value))
		{
			// полиморфный слот: runtime-тип производнее объявленного — гость при null-слоте
			// создал бы экземпляр объявленного типа, и записи полей производного («path.D»)
			// молча терялись (F2). Служебная запись «path$t» не совпадает ни с одним
			// синтаксисом путей: поля идут с «.», элементы — с «[»/«{»/«<», маркер — с «#n»
			// (Esc экранирует эти символы в именах полей и текстах элементов)
			if (type != declaredType)
			{
				context.Output[path + "$t"] = "t:" + type.FullName;
			}
			WalkObject(context, path, value, type, depth);
			context.Visited.Remove(value);
		}
	}

	// ---------------------------------------------------------------- применение

	/// <summary>Применить записи к объекту; возвращает число применённых листьев.</summary>
	public static int Apply(object root, string rootName, IDictionary<string, string> entries, IEntityRefs refs)
	{
		if (root == null)
		{
			return 0;
		}
		var applier = new Applier { Entries = entries, Refs = refs, Assembly = root.GetType().Assembly };
		applier.ApplyObject(rootName, root, 0);
		return applier.Count;
	}

	/// <summary>Применить статические поля: типы ищутся по имени в сборке мода.</summary>
	public static int ApplyStatics(Assembly assembly, IDictionary<string, string> entries, IEntityRefs refs)
	{
		var applier = new Applier { Entries = entries, Refs = refs, Assembly = assembly };
		var byType = new Dictionary<string, List<FieldInfo>>(StringComparer.Ordinal);
		foreach (var type in assembly.GetTypes())
		{
			if (type.FullName == null || type.IsGenericTypeDefinition)
			{
				continue;
			}
			string prefix = $"S:{Esc(type.FullName)}.";
			bool any = false;
			foreach (string key in entries.Keys)
			{
				if (key.StartsWith(prefix, StringComparison.Ordinal))
				{
					any = true;
					break;
				}
			}
			if (!any)
			{
				continue;
			}
			foreach (var field in StaticFieldsOf(type))
			{
				var captured = field;
				applier.ApplySlot($"{prefix}{Esc(field.Name)}", field.FieldType, () => SafeGet(captured, null), v => captured.SetValue(null, v), 1);
			}
		}
		return applier.Count;
	}

	private sealed class Applier
	{
		public IDictionary<string, string> Entries;

		public IEntityRefs Refs;

		public Assembly Assembly;

		public int Count;

		public void ApplyObject(string path, object owner, int depth)
		{
			foreach (var field in FieldsOf(owner.GetType()))
			{
				if (field.IsInitOnly && IsLeaf(field.FieldType))
				{
					continue;
				}
				var captured = field;
				ApplySlot($"{path}.{Esc(field.Name)}", field.FieldType, () => SafeGet(captured, owner), v => captured.SetValue(owner, v), depth + 1);
			}
		}

		public void ApplySlot(string path, Type type, Func<object> get, Action<object> set, int depth)
		{
			if (depth > MaxDepth || IsSkipped(type))
			{
				return;
			}
			// съёмка на хосте диспетчеризируется по runtime-типу значения, а применение —
			// по объявленному типу поля: записи полей, объявленных object/интерфейсом/
			// абстрактным классом, молча отбрасывались. Если экземпляр уже существует —
			// применяем по его фактическому типу (M-73)
			bool byRuntime = false;
			var declaredType = type;
			if (type == typeof(object) || type.IsAbstract)
			{
				var runtime = get()?.GetType();
				if (runtime != null && !IsSkipped(runtime))
				{
					type = runtime;
					byRuntime = true;
				}
			}
			if (Entries.TryGetValue(path, out string text))
			{
				if (text == Null)
				{
					// Nullable<T> принимает null через SetValue — без этого сброс
					// nullable-поля в null не применялся (M-74)
					if (!type.IsValueType || Nullable.GetUnderlyingType(type) != null)
					{
						Try(() => set(null));
					}
					return;
				}
				var leafType = Nullable.GetUnderlyingType(type) ?? type;
				// object-слот без экземпляра (элемент ArrayList, значение Hashtable):
				// диспетчеризация по runtime-типу невозможна, лист восстанавливается
				// по тексту записи (M-73)
				if (IsLeaf(leafType) || leafType == typeof(object))
				{
					// смена типа листа в object-слоте (F3): хост кодирует значение по
					// СВОЕМУ runtime-типу, а тип выше подменён типом устаревшего значения
					// гостя — строгий декод отказал, и запись терялась навсегда. Откат
					// к теговому восстановлению, как для пустого object-слота (M-73)
					if (TryDecodeLeaf(leafType, text, Assembly, out object leaf)
						|| (byRuntime && leafType != typeof(object) && TryDecodeLeaf(typeof(object), text, Assembly, out leaf)))
					{
						Try(() => set(leaf));
						return;
					}
					if (IsLeaf(leafType))
					{
						return;
					}
				}
				if (Refs != null && (Refs.IsEntityType(type) || (type == typeof(object) && text.Length > 0 && text[0] == '@')))
				{
					if (Refs.TryDecode(type, text, out object entity))
					{
						Try(() => set(entity));
					}
					return;
				}
			}
			if (type.IsValueType && !type.IsPrimitive && !type.IsEnum)
			{
				// Nullable<T> с составным T: боксинг значения на хосте разворачивается
				// в T, записи снимка — подполя базового типа («path.X»), а
				// FieldsOf(Nullable<T>) рвётся на «System»-базе с нулём полей — слот
				// никогда не применялся (F1). Применяем подполя T и кладём собранную
				// копию обратно: SetValue принимает boxed T в Nullable-слот, маркер
				// «~» разобран веткой выше
				type = Nullable.GetUnderlyingType(type) ?? type;
				object boxed = get() ?? Activator.CreateInstance(type);
				int before = Count;
				foreach (var field in FieldsOf(type))
				{
					var captured = field;
					ApplySlot($"{path}.{Esc(field.Name)}", field.FieldType, () => SafeGet(captured, boxed), v => captured.SetValue(boxed, v), depth + 1);
				}
				if (Count != before)
				{
					Try(() => set(boxed));
				}
				return;
			}
			if (!Entries.TryGetValue(path + "#n", out string countText))
			{
				// Дельта без «path#n» (размер коллекции не менялся): раньше уходили в
				// ApplyClass, который для коллекций модов — no-op, и дельта не применялась
				// вовсе. Теперь применяем только пришедшие элементы ПОВЕРХ существующих
				// (merge); полная перестройка с Clear — только для снимков с маркером #n,
				// где хост обязан прислать все элементы (см. ModFieldSync.TickHost)
				if (typeof(IDictionary).IsAssignableFrom(type))
				{
					ApplyDictionary(path, type, get, set, depth, full: false);
					return;
				}
				if (IsSet(type))
				{
					ApplySet(path, type, get, set, full: false);
					return;
				}
				if (type.IsArray || typeof(IList).IsAssignableFrom(type))
				{
					ApplyListMerge(path, type, get, depth);
					return;
				}
				ApplyClass(path, type, declaredType, new Slot(get, set), depth);
				return;
			}
			if (!int.TryParse(countText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) || count < 0 || count > MaxEntries)
			{
				return;
			}
			if (type.IsArray)
			{
				ApplyArray(path, type, count, get, set, depth);
			}
			else if (typeof(IDictionary).IsAssignableFrom(type))
			{
				ApplyDictionary(path, type, get, set, depth, full: true);
			}
			else if (IsSet(type))
			{
				ApplySet(path, type, get, set, full: true);
			}
			else if (typeof(IList).IsAssignableFrom(type))
			{
				ApplyList(path, type, count, get, set, depth);
			}
		}

		/// <summary>Чтение и запись одного слота поля: группа для передачи в ApplyClass.</summary>
		private sealed class Slot
		{
			public Slot(Func<object> get, Action<object> set)
			{
				Get = get;
				Set = set;
			}

			public Func<object> Get { get; }

			public Action<object> Set { get; }
		}

		private void ApplyClass(string path, Type type, Type declaredType, Slot slot, int depth)
		{
			if (type.IsValueType || type.Assembly != Assembly || type.IsAbstract)
			{
				return;
			}
			// полиморфный слот (F2): хост везёт runtime-тип записью «path$t» («~» — тип
			// вернулся к объявленному: исчезнувший ключ ModFieldSync шлёт записью-нуль).
			// НАЛИЧИЕ записи в сообщении = подтверждение типа хоста: дифф TickHost шлёт
			// только изменившиеся записи, и без «$t» тип считаем неизменным — живой
			// экземпляр не трогаем, поля применяются поверх по его фактическому типу,
			// как до правки (контракт симметрии хост/гость: нет «$t» в диффе = тип
			// не менялся). Тип из сети валидируется: класс той же сборки, производный
			// от ОБЪЯВЛЕННОГО типа слота, — мусор откатывается к прежнему применению
			bool polyKnown = Entries.TryGetValue(path + "$t", out string polyText);
			if (polyKnown)
			{
				// валидация именно по declaredType: type в ApplySlot подменён (M-73)
				// runtime-типом устаревшего значения гостя, и проверка по нему отвергала
				// сиблингов в object/абстрактных слотах — слот навсегда оставался старого
				// типа, поля нового молча терялись
				var wanted = polyText == Null ? declaredType : ResolvePolyType(Assembly, polyText);
				if (wanted != null && !wanted.IsAbstract && !wanted.IsValueType
					&& wanted.Assembly == Assembly && declaredType.IsAssignableFrom(wanted))
				{
					type = wanted;
				}
			}
			object instance = slot.Get();
			if (instance == null)
			{
				string prefix = path + ".";
				bool any = false;
				foreach (string key in Entries.Keys)
				{
					if (key.StartsWith(prefix, StringComparison.Ordinal))
					{
						any = true;
						break;
					}
				}
				if (!any)
				{
					return;
				}
				instance = RecreatePolymorphic(type, null, slot.Set);
			}
			else if (polyKnown && instance.GetType() != type)
			{
				// живой экземпляр другого типа — только при подтверждённой записью «$t»
				// смене типа хоста: дельта не везёт неизменённые записи общих полей,
				// пересоздаём с переносом их значений, иначе пересоздание затирало бы их
				// значениями по умолчанию
				instance = RecreatePolymorphic(type, instance, slot.Set);
			}
			if (instance == null)
			{
				return;
			}
			ApplyObject(path, instance, depth);
		}

		// Пересоздание живого экземпляра слота в подтверждённый записью «$t» новый тип:
		// общий построитель для null-слота и смены runtime-типа. Отказ создания или
		// установки возвращает null — слот остаётся прежним/несозданным, применение
		// остальных путей продолжается
		private object RecreatePolymorphic(Type type, object live, Action<object> set)
		{
			object replacement;
			try
			{
				replacement = Activator.CreateInstance(type, true);
			}
			catch (Exception swallowed)
			{
				// тип без беспараметрового конструктора (например, абстрактная база в
				// повреждённой записи) — создать нельзя, слот не трогаем; отказ виден
				// в журнале первым случаем за сессию
				MpLog.Swallowed("ModFieldCodec.RecreatePolymorphic", swallowed);
				return null;
			}
			if (live != null)
			{
				CopySharedFields(live, replacement);
			}
			object created = replacement;
			return Try(() => set(created)) ? replacement : null;
		}

		private void ApplyArray(string path, Type type, int count, Func<object> get, Action<object> set, int depth)
		{
			var elementType = type.GetElementType();
			var array = get() as Array;
			if (array == null || array.Length != count)
			{
				array = Array.CreateInstance(elementType, count);
				var created = array;
				if (!Try(() => set(created)))
				{
					return;
				}
			}
			for (int i = 0; i < count; i++)
			{
				int index = i;
				ApplySlot($"{path}[{i}]", elementType, () => array.GetValue(index), v => array.SetValue(v, index), depth + 1);
			}
		}

		private void ApplyList(string path, Type type, int count, Func<object> get, Action<object> set, int depth)
		{
			var list = get() as IList;
			if (list == null)
			{
				try
				{
					list = (IList)Activator.CreateInstance(type, true);
				}
				catch (Exception)
				{
					return;
				}
				var created = list;
				if (!Try(() => set(created)))
				{
					return;
				}
			}
			// необобщённые списки (ArrayList) не реализуют IList<>: раньше элементы
			// молча отбрасывались — применяем их как object, тип диспетчеризируется
			// по runtime-значению либо восстанавливается по тексту (M-73)
			var elementType = ElementTypeOf(type) ?? typeof(object);
			try
			{
				while (list.Count > count)
				{
					list.RemoveAt(list.Count - 1);
				}
				while (list.Count < count)
				{
					list.Add(elementType.IsValueType ? Activator.CreateInstance(elementType) : null);
				}
			}
			catch (Exception)
			{
				return;
			}
			for (int i = 0; i < count; i++)
			{
				int index = i;
				ApplySlot($"{path}[{i}]", elementType, () => list[index], v => list[index] = v, depth + 1);
			}
		}

		private void ApplyDictionary(string path, Type type, Func<object> get, Action<object> set, int depth, bool full)
		{
			var dictionary = get() as IDictionary;
			if (dictionary == null)
			{
				try
				{
					dictionary = (IDictionary)Activator.CreateInstance(type, true);
				}
				catch (Exception)
				{
					return;
				}
				var created = dictionary;
				if (!Try(() => set(created)))
				{
					return;
				}
				// свежесозданный словарь пуст — работаем как полный снимок
				full = true;
			}
			// необобщённые словари (Hashtable) не реализуют IDictionary<,>: раньше
			// записи молча отбрасывались — ключи и значения применяются как object,
			// тип восстанавливается по тексту (M-73)
			var arguments = GenericArgumentsOf(type, typeof(IDictionary<,>));
			var keyType = arguments?[0] ?? typeof(object);
			var valueType = arguments?[1] ?? typeof(object);
			string prefix = path + "{";
			var keys = new List<string>();
			foreach (string key in Entries.Keys)
			{
				if (key.StartsWith(prefix, StringComparison.Ordinal))
				{
					int close = key.IndexOf('}', prefix.Length);
					if (close > 0)
					{
						string head = key.Substring(0, close + 1);
						if (!keys.Contains(head))
						{
							keys.Add(head);
						}
					}
				}
			}
			// полная перестройка — только для полного снимка (хост прислал все элементы);
			// дельта мёржится поверх существующего, иначе терялись бы неизменённые ключи
			if (full)
			{
				try
				{
					dictionary.Clear();
				}
				catch (Exception)
				{
					return;
				}
			}
			foreach (string head in keys)
			{
				string keyText = Unesc(head.Substring(prefix.Length, head.Length - prefix.Length - 1));
				if (!TryDecodeLeaf(keyType, keyText, Assembly, out object key))
				{
					continue;
				}
				object value;
				if (!full && dictionary.Contains(key))
				{
					// merge: применяем дельту к существующему значению ключа
					value = dictionary[key];
				}
				else
				{
					value = valueType.IsValueType ? Activator.CreateInstance(valueType) : null;
				}
				ApplySlot(head, valueType, () => value, v => value = v, depth + 1);
				Try(() => dictionary[key] = value);
			}
		}

		private void ApplySet(string path, Type type, Func<object> get, Action<object> set, bool full)
		{
			object instance = get();
			if (instance == null)
			{
				try
				{
					instance = Activator.CreateInstance(type, true);
				}
				catch (Exception)
				{
					return;
				}
				object created = instance;
				if (!Try(() => set(created)))
				{
					return;
				}
				// свежесозданное множество пусто — работаем как полный снимок
				full = true;
			}
			var arguments = GenericArgumentsOf(type, typeof(ISet<>));
			if (arguments == null)
			{
				return;
			}
			var clear = type.GetMethod("Clear");
			var add = type.GetMethod("Add", new[] { arguments[0] });
			if ((full && clear == null) || add == null)
			{
				return;
			}
			string prefix = path + "<";
			try
			{
				// Clear — только для полного снимка; дельта просто добавляет элементы
				// (множество идемпотентно к повторному Add)
				if (full)
				{
					clear.Invoke(instance, null);
				}
				foreach (string key in Entries.Keys)
				{
					if (key.StartsWith(prefix, StringComparison.Ordinal) && key.EndsWith(">", StringComparison.Ordinal))
					{
						string elementText = Unesc(key.Substring(prefix.Length, key.Length - prefix.Length - 1));
						if (TryDecodeLeaf(arguments[0], elementText, Assembly, out object element))
						{
							add.Invoke(instance, new[] { element });
							Count++;
						}
					}
				}
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("ModFieldCodec", swallowed);
			}
		}

		// Дельта списка/массива без «path#n»: применяем пришедшие индексы поверх
		// существующего экземпляра, не трогая размер и отсутствующие индексы
		private void ApplyListMerge(string path, Type type, Func<object> get, int depth)
		{
			if (get() is not IList list)
			{
				return;
			}
			string prefix = path + "[";
			foreach (string key in Entries.Keys)
			{
				if (!key.StartsWith(prefix, StringComparison.Ordinal) || !key.EndsWith("]", StringComparison.Ordinal))
				{
					continue;
				}
				string indexText = key.Substring(prefix.Length, key.Length - prefix.Length - 1);
				if (!int.TryParse(indexText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index) || index < 0 || index >= list.Count)
				{
					continue;
				}
				var elementType = type.IsArray ? type.GetElementType() : null;
				if (elementType == null)
				{
					// null-элемент generic-списка: тип не вычислить по значению гостя —
					// берём его из IList<>, как ApplyList, иначе запись дельты терялась
					// до следующего полного снимка с маркером (F4)
					elementType = list[index]?.GetType() ?? ElementTypeOf(type);
				}
				if (elementType == null)
				{
					continue;
				}
				int capturedIndex = index;
				ApplySlot(key, elementType, () => list[capturedIndex], v => list[capturedIndex] = v, depth + 1);
			}
		}

		private bool Try(Action action)
		{
			try
			{
				action();
				Count++;
				return true;
			}
			catch (Exception swallowed)
			{
				// отказ сеттера виден в журнале (первый случай за сессию), применение продолжается
				MpLog.Swallowed("ModFieldCodec.Try", swallowed);
				return false;
			}
		}
	}

	// ---------------------------------------------------------------- типы и значения

	private static bool IsLeaf(Type type)
	{
		return type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal);
	}

	private static bool IsSkipped(Type type)
	{
		if (type == null || type.IsPointer || type == typeof(Type) || typeof(Delegate).IsAssignableFrom(type)
			|| typeof(MemberInfo).IsAssignableFrom(type) || typeof(System.Threading.Thread).IsAssignableFrom(type)
			|| typeof(Assembly).IsAssignableFrom(type) || typeof(System.IO.Stream).IsAssignableFrom(type))
		{
			return true;
		}
		// игровые и Unity-объекты не копируются целиком (ссылки на сущности — через IEntityRefs)
		for (var current = type; current != null; current = current.BaseType)
		{
			string name = current.FullName;
			if (name == "UnityEngine.Object" || name == "UnityEngine.Component" || name == "UnityEngine.MonoBehaviour")
			{
				return true;
			}
		}
		return false;
	}

	private static bool IsSet(Type type)
	{
		foreach (var contract in type.GetInterfaces())
		{
			if (contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(ISet<>))
			{
				return true;
			}
		}
		return false;
	}

	private static Type[] GenericArgumentsOf(Type type, Type genericContract)
	{
		foreach (var contract in type.GetInterfaces())
		{
			if (contract.IsGenericType && contract.GetGenericTypeDefinition() == genericContract)
			{
				return contract.GetGenericArguments();
			}
		}
		return null;
	}

	private static Type ElementTypeOf(Type type)
	{
		var arguments = GenericArgumentsOf(type, typeof(IList<>));
		return arguments?[0];
	}

	private static string EncodeLeaf(object value)
	{
		switch (value)
		{
			case string text:
				return "s:" + text;
			// «b:»/«c:» — теги типа: bool и char в object-слоте (элемент ArrayList,
			// ключ/значение Hashtable, поле object) иначе неотличимы от числа и
			// декодировались на госте в long навсегда (F3)
			case bool flag:
				return flag ? "b:1" : "b:0";
			case float single:
				return single.ToString("R", CultureInfo.InvariantCulture);
			case double number:
				return number.ToString("R", CultureInfo.InvariantCulture);
			case decimal money:
				return money.ToString(CultureInfo.InvariantCulture);
			case char character:
				return "c:" + ((int)character).ToString(CultureInfo.InvariantCulture);
		}
		if (value.GetType().IsEnum)
		{
			// enum на ulong-основе со значением > long.MaxValue валит Convert.ToInt64,
			// и общий catch хоста обрывал репликацию всех последующих паков (M-72)
			string number;
			try
			{
				number = Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
			}
			catch (OverflowException)
			{
				number = Convert.ToUInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
			}
			// «e:Тип:число»: тип enum'а в object-слоте на госте не от кого узнать —
			// вместе с числом везём его FullName, иначе там поселяется long (F3)
			return "e:" + value.GetType().FullName + ":" + number;
		}
		return Convert.ToString(value, CultureInfo.InvariantCulture);
	}

	private static bool TryDecodeLeaf(Type type, string text, Assembly assembly, out object value)
	{
		value = null;
		try
		{
			if (type == typeof(object))
			{
				// лист без известного типа (элемент ArrayList, ключ/значение Hashtable):
				// тип восстанавливаем по тегу текста — «s:» строка, «b:» bool, «c:» char,
				// «e:Тип:число» enum; число без тега — long, затем double. Теги b/c/e
				// закрывают F3: раньше bool/enum/char кодировались числом и в object-слоте
				// навсегда превращались в long, ломая каст в коде мода (M-73)
				if (text.StartsWith("s:", StringComparison.Ordinal))
				{
					value = text.Substring(2);
					return true;
				}
				if (text.StartsWith("b:", StringComparison.Ordinal))
				{
					value = text == "b:1";
					return text == "b:1" || text == "b:0";
				}
				if (text.StartsWith("c:", StringComparison.Ordinal)
					&& int.TryParse(text.Substring(2), NumberStyles.Integer, CultureInfo.InvariantCulture, out int character))
				{
					value = (char)character;
					return true;
				}
				if (text.StartsWith("e:", StringComparison.Ordinal))
				{
					int split = text.IndexOf(':', 2);
					if (split > 2)
					{
						var enumType = ResolveEnumType(assembly, text.Substring(2, split - 2));
						if (enumType != null)
						{
							value = ToEnum(enumType, text.Substring(split + 1));
							return true;
						}
						// тип не разрешился (например, его сборка ещё не загружена) —
						// оставляем хотя бы число, как до правки
						if (long.TryParse(text.Substring(split + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out long fallback))
						{
							value = fallback;
							return true;
						}
					}
					return false;
				}
				if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long integer))
				{
					value = integer;
					return true;
				}
				if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double floating))
				{
					value = floating;
					return true;
				}
				return false;
			}
			if (type == typeof(string))
			{
				if (!text.StartsWith("s:", StringComparison.Ordinal))
				{
					return false;
				}
				value = text.Substring(2);
				return true;
			}
			if (type == typeof(bool))
			{
				value = text == "b:1";
				return text == "b:1" || text == "b:0";
			}
			if (type.IsEnum)
			{
				// «e:Тип:число» (EncodeLeaf): имя типа нужно только object-слотам,
				// здесь тип известен — снимаем тег и парсим число
				if (text.StartsWith("e:", StringComparison.Ordinal))
				{
					int split = text.IndexOf(':', 2);
					text = text.Substring(split + 1);
				}
				value = ToEnum(type, text);
				return true;
			}
			if (type == typeof(char))
			{
				value = (char)int.Parse(text.Substring(2), CultureInfo.InvariantCulture);
				return true;
			}
			if (type == typeof(decimal))
			{
				value = decimal.Parse(text, CultureInfo.InvariantCulture);
				return true;
			}
			if (type.IsPrimitive)
			{
				value = Convert.ChangeType(text, type, CultureInfo.InvariantCulture);
				return true;
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ModFieldCodec", swallowed);
		}
		return false;
	}

	// отрицательные значения закодированы как long, ulong-enum'ы больше
	// long.MaxValue — как ulong (зеркало EncodeLeaf, M-72)
	private static object ToEnum(Type type, string number)
	{
		return number.StartsWith("-", StringComparison.Ordinal)
			? Enum.ToObject(type, long.Parse(number, CultureInfo.InvariantCulture))
			: Enum.ToObject(type, ulong.Parse(number, CultureInfo.InvariantCulture));
	}

	// enum из object-слота («e:Тип:число») известен только по имени: ищем тип
	// в сборке корня (свои enum'ы — обычный случай), затем по загруженным
	// сборкам (BCL вроде DayOfWeek и enum'ы соседних модов)
	private static Type ResolveEnumType(Assembly assembly, string fullName)
	{
		var type = assembly?.GetType(fullName, false) ?? Type.GetType(fullName, false);
		if (type == null)
		{
			foreach (var loaded in AppDomain.CurrentDomain.GetAssemblies())
			{
				type = loaded.GetType(fullName, false);
				if (type != null)
				{
					break;
				}
			}
		}
		return type != null && type.IsEnum ? type : null;
	}

	// Runtime-тип полиморфного слота из записи «path$t» (значение «t:FullName», F2):
	// ищем только в сборке мода — гейт ApplyClass принимает типы той же сборки, что и
	// объявленный тип слота. FullName закрытых generic'ов («Тип`1[Аргумент]») не
	// резолвится — null, слот применяется по объявленному типу, как раньше
	private static Type ResolvePolyType(Assembly assembly, string text)
	{
		if (!text.StartsWith("t:", StringComparison.Ordinal))
		{
			return null;
		}
		try
		{
			return assembly.GetType(text.Substring(2), false);
		}
		catch (Exception swallowed)
		{
			// повреждённое имя из сети (ArgumentException при невалидном имени — даже
			// с throwOnError=false) не должно ронять применение пака
			MpLog.Swallowed("ModFieldCodec.ResolvePolyType", swallowed);
			return null;
		}
	}

	// ---------------------------------------------------------------- экранирование путей

	private static string Esc(string text)
	{
		if (text == null)
		{
			return "";
		}
		var builder = new StringBuilder(text.Length + 8);
		foreach (char c in text)
		{
			switch (c)
			{
				case '%': builder.Append("%25"); break;
				case '.': builder.Append("%2E"); break;
				case '[': builder.Append("%5B"); break;
				case ']': builder.Append("%5D"); break;
				case '{': builder.Append("%7B"); break;
				case '}': builder.Append("%7D"); break;
				case '<': builder.Append("%3C"); break;
				case '>': builder.Append("%3E"); break;
				case '#': builder.Append("%23"); break;
				default: builder.Append(c); break;
			}
		}
		return builder.ToString();
	}

	private static string Unesc(string text)
	{
		return text.Replace("%3E", ">").Replace("%3C", "<").Replace("%7D", "}").Replace("%7B", "{")
			.Replace("%5D", "]").Replace("%5B", "[").Replace("%2E", ".").Replace("%23", "#").Replace("%25", "%");
	}
}
