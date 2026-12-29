using System.Collections.Generic;

namespace VoxelTycoonMP.Net;

// Данные, которые принадлежат одному миру. Сборка мода одна на весь процесс, и обычная статика
// переживает смену мира: каждое поле приходилось сбрасывать руками, а забытое уходило в чужой мир
// (так сейв одной партии записывался поверх другой). Здесь тип держит свои поля в одном объекте, а
// старт мира заменяет все такие объекты новыми — перечислять их нигде не нужно.
public abstract class WorldData
{
	private static readonly List<WorldData> OfWorld = new();

	private static readonly List<WorldData> OfParty = new();

	private protected WorldData(bool ofParty)
	{
		var scope = ofParty ? OfParty : OfWorld;
		lock (scope)
		{
			scope.Add(this);
		}
	}

	/// <summary>Начинается новый мир: данные прошлого забыты. Звать до чтения сейва.</summary>
	public static void StartNewWorld()
	{
		ResetAll(OfWorld);
	}

	/// <summary>Мир закрыт: данные партии (PartyData) забыты. На старте мира их чистить нельзя —
	/// гость получает компании от хоста ещё до загрузки мира.</summary>
	public static void CloseParty()
	{
		ResetAll(OfParty);
	}

	private static void ResetAll(List<WorldData> scope)
	{
		WorldData[] all;
		lock (scope)
		{
			all = scope.ToArray();
		}
		// вне лока: Reset берёт замок типа, а под ним может создаваться новый WorldData
		foreach (var data in all)
		{
			data.Reset();
		}
	}

	/// <summary>Забыть данные только этого типа (выход из партии, новая игра).</summary>
	public abstract void Reset();
}

/// <summary>Поля одного типа, живущие вместе с миром: <c>private static readonly WorldData&lt;State&gt;
/// World = new();</c>. T — вложенный класс с этими полями; значения по умолчанию — в нём же.</summary>
public class WorldData<T> : WorldData where T : class, new()
{
	private readonly object _gate;

	private volatile T _current = new();

	/// <summary>gate — замок, под которым тип читает и пишет свои поля: подмена не случится посреди
	/// его работы. Поле замка объявлять выше.</summary>
	public WorldData(object gate = null) : this(false, gate)
	{
	}

	private protected WorldData(bool ofParty, object gate) : base(ofParty)
	{
		_gate = gate ?? new object();
	}

	public T Current => _current;

	public sealed override void Reset()
	{
		lock (_gate)
		{
			_current = new T();
		}
	}
}

/// <summary>То же для данных партии — компаний, контрактов, лицензий: они приходят от хоста и до
/// загрузки мира, поэтому забываются не на старте мира, а когда он закрыт.</summary>
public sealed class PartyData<T> : WorldData<T> where T : class, new()
{
	public PartyData(object gate = null) : base(true, gate)
	{
	}
}
