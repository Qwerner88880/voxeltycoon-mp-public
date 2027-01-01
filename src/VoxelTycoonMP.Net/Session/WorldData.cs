using System;
using System.Collections.Generic;

namespace VoxelTycoonMP.Net;

// Данные, которые принадлежат одному миру. Сборка мода одна на весь процесс, и обычная статика
// переживает смену мира: каждое поле приходилось сбрасывать руками, а забытое уходило в чужой мир
// (так сейв одной партии записывался поверх другой). Здесь тип держит свои поля в одном объекте, а
// старт мира заменяет все такие объекты новыми — перечислять их нигде не нужно.
public abstract class WorldData
{
	private static readonly List<WorldData> OfWorld = new();

	// чему принадлежат данные: от этого зависит, когда они забываются
	private protected enum Lifetime
	{
		World,
		Party,
		Session
	}

	private readonly Lifetime _lifetime;

	private protected WorldData(Lifetime lifetime)
	{
		_lifetime = lifetime;
		lock (OfWorld)
		{
			OfWorld.Add(this);
		}
	}

	/// <summary>Начинается новый мир: данные прошлого забыты. Звать до чтения сейва.</summary>
	public static void StartNewWorld()
	{
		ResetAll(Lifetime.World);
	}

	/// <summary>Мир закрыт: данные партии (PartyData) забыты. На старте мира их чистить нельзя —
	/// гость получает компании от хоста ещё до загрузки мира.</summary>
	public static void CloseParty()
	{
		ResetAll(Lifetime.Party);
	}

	/// <summary>Сетевая игра закончилась или сменился хост: данные связи (SessionData) забыты.
	/// Мир при этом может остаться открытым — его данные не трогаются.</summary>
	public static void EndSession()
	{
		ResetAll(Lifetime.Session);
	}

	// данные мира, которые не должны пережить и конец сетевой игры в том же мире
	private protected virtual bool AlsoEndsWithSession => false;

	private static void ResetAll(Lifetime lifetime)
	{
		WorldData[] all;
		lock (OfWorld)
		{
			all = OfWorld.ToArray();
		}
		// вне лока: Reset берёт замок типа, а под ним может создаваться новый WorldData
		List<Exception> failures = null;
		foreach (var data in all)
		{
			if (data._lifetime != lifetime && !(lifetime == Lifetime.Session && data.AlsoEndsWithSession))
			{
				continue;
			}
			try
			{
				data.Reset();
			}
			catch (Exception ex)
			{
				// остальные данные прошлой игры всё равно должны быть забыты
				MpLog.Error($"{data.GetType()} was not reset: {ex.Message}");
				(failures ??= new List<Exception>()).Add(ex);
			}
		}
		// молчать нельзя: что-то из прошлой игры осталось
		if (failures != null)
		{
			throw new AggregateException($"{failures.Count} holder(s) kept data of the previous game", failures);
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
	public WorldData(object gate = null) : this(Lifetime.World, gate)
	{
	}

	private protected WorldData(Lifetime lifetime, object gate) : base(lifetime)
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
	public PartyData(object gate = null) : base(Lifetime.Party, gate)
	{
	}
}

/// <summary>То же для данных сетевой игры — очередей, отметок времени, списков соседей: они
/// забываются, когда игра по сети закончилась, хост сменился или гость вошёл заново.</summary>
public sealed class SessionData<T> : WorldData<T> where T : class, new()
{
	public SessionData(object gate = null) : base(Lifetime.Session, gate)
	{
	}
}

/// <summary>Данные мира, связанные с сетевой игрой: забываются и на старте нового мира, и когда игра
/// по сети закончилась, а мир остался открытым (сверка мира с хостом).</summary>
public sealed class WorldSessionData<T> : WorldData<T> where T : class, new()
{
	private protected override bool AlsoEndsWithSession => true;

	public WorldSessionData(object gate = null) : base(Lifetime.World, gate)
	{
	}
}
