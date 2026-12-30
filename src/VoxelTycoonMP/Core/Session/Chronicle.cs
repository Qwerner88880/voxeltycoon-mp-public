using System;
using System.Collections.Generic;
using System.Threading;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

/// <summary>Летопись подтверждённых действий. Единственный источник записи —
/// ХОСТ после окончательного результата операции (ApplyResult.Applied / rejected не попадает).
/// Идентификатор события = sessionId + seq хоста; дедуп — по EventId при доставке,
/// НЕ «имя+координата+окно» (склеивал бы реальные повторные действия). Клиенты получают
/// событие бродкастом и снимок при входе; resync/загрузка/реплей журнала событиями
/// НЕ являются. Только сессия (кольцо 500), очистка при выходе.</summary>
public static class Chronicle
{
	public enum Verb
	{
		Built = 0,
		Removed = 1,
		Electrified = 2,
		Terrain = 3
	}

	public sealed class Event
	{
		public long EventId;

		public string SessionId;

		public int ActorPlayerId;

		public string ActorName;

		public string ActorCompany;

		// стабильный ключ для фильтра «моя компания» — ActorCompany хранит ИМЯ на момент
		// события (для отображения), переименование компании отрывало бы старые записи от
		// фильтра, а два тёзки — смешивали бы их
		public string ActorCompanyGuid;

		public long HostTimeUtcTicks;

		public Verb Action;

		public string What;

		public int Count;

		public int X = int.MinValue;

		public int Z = int.MinValue;

		public long OpSeq;

		public bool Partial;
	}

	private const int MaxEvents = 500;

	private static readonly object _gate = new();

	private static long _nextSeq;

	// ревизия ленты для поллинга UI (PlayersWindow.Chronicle). Сегодня все писатели —
	// главный поток, но инкремент атомарен: будущий фоновый писатель не сможет
	// потерять инкремент и оставить ленту без пересборки до следующего события
	private static int _revision;

	// кольцо ленты принадлежит партии: между партиями дизайном выживает только хвост из меты сейва
	private sealed class State
	{
		public readonly List<Event> Events = new();

		// верхняя граница известных EventId (своих и восстановленных из меты):
		// забывается вместе с лентой, поднимается в Apply — см. BuildEventIdLocked
		public long MaxKnownEventId;

		// новая пустая лента — тоже изменение: без этого окно хроники не перестроилось бы
		public State() => Interlocked.Increment(ref _revision);
	}

	private static readonly SessionData<State> Session = new(_gate);

	private static List<Event> _events => Session.Current.Events;

	private static long _maxKnownEventId
	{
		get => Session.Current.MaxKnownEventId;
		set => Session.Current.MaxKnownEventId = value;
	}

	public static int Revision => Volatile.Read(ref _revision);

	/// <summary>Хост: зафиксировать подтверждённое действие. Вызывать ТОЛЬКО после
	/// окончательного результата (Applied). Массовая операция = одна запись (count).</summary>
	public static void RecordHost(Verb action, string what, int count, int x, int z, long opSeq, bool partial)
	{
		try
		{
			var @event = new Event
			{
				SessionId = MultiplayerState.SessionId,
				ActorPlayerId = MpOpContext.ActorPlayerId,
				ActorName = CurrentActorName(),
				ActorCompany = CurrentActorCompany(),
				ActorCompanyGuid = CurrentActorCompanyGuid(),
				HostTimeUtcTicks = DateTime.UtcNow.Ticks,
				Action = action,
				What = what ?? "",
				Count = Math.Max(1, count),
				X = x,
				Z = z,
				OpSeq = opSeq,
				Partial = partial
			};
			lock (_gate)
			{
				// id строим под _gate: BuildEventIdLocked читает/пишет _maxKnownEventId,
				// которую поднимает и Apply (восстановление хвоста из меты)
				@event.EventId = BuildEventIdLocked();
					_events.Add(@event);
					while (_events.Count > MaxEvents)
					{
						_events.RemoveAt(0);
					}
				}
				Interlocked.Increment(ref _revision);
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"Chronicle.RecordHost: {ex.Message}");
			}
	}

	/// <summary>Клиент: применить бродкаст/снимок события. Дубль по EventId игнорируется.</summary>
	public static void Apply(string json)
	{
		try
		{
			var @event = MpJson.Deserialize<Event>(json);
			if (@event == null || string.IsNullOrEmpty(@event.SessionId) || @event.EventId == 0)
			{
				return;
			}
			lock (_gate)
			{
				if (!IsKnownLocked(@event.SessionId, @event.EventId))
				{
					_events.Add(@event);
					if (@event.EventId > _maxKnownEventId)
					{
						_maxKnownEventId = @event.EventId;
					}
					while (_events.Count > MaxEvents)
					{
						_events.RemoveAt(0);
					}
				}
				else
				{
					return;
				}
			}
			Interlocked.Increment(ref _revision);
		}
		catch (Exception ex)
		{
			// летопись — уведомления игрока: состояние мира не меняет, событие выпадает из ленты, не из мира
			MpLog.Swallowed("Chronicle.Apply", ex);
		}
	}

	/// <summary>Снимок для нового участника (хост): события с EventId больше
	/// afterEventId (0 — весь буфер). Порядок возрастания. Тот же фильтр хост
	/// применяет для извлечения только что записанного события:
	/// SnapshotJsonAfter(LastEventId - 1)?[0].</summary>
	public static List<string> SnapshotJsonAfter(long afterEventId)
	{
		return SnapshotJsonAfter(afterEventId, int.MaxValue);
	}

	/// <summary>Хвост последних max событий в json — для персистентности в мете
	/// сейва (roadmap: перезапуск хоста не стирает летопись).</summary>
	public static List<string> TailJson(int max)
	{
		return SnapshotJsonAfter(0, max);
	}

	private static List<string> SnapshotJsonAfter(long afterEventId, int max)
	{
		var jsons = new List<string>();
		lock (_gate)
		{
			int from = 0;
			if (max != int.MaxValue)
			{
				// хвост: пропускаем голову, оставляя последние max событий
				from = Math.Max(0, _events.Count - max);
			}
			for (int i = from; i < _events.Count; i++)
			{
				if (_events[i].EventId > afterEventId)
				{
					jsons.Add(MpJson.Serialize(_events[i]));
				}
			}
		}
		return jsons;
	}

	/// <summary>Последний EventId ленты (0 — пуста). Хост-код читает сразу после RecordHost,
	/// чтобы извлечь только что записанное событие для бродкаста — паттерн
	/// SnapshotJsonAfter(LastEventId - 1)?[0]. Дельта-запросов по этой границе нет:
	/// реконнект получает полный снимок, дедуп на клиенте — по (SessionId, EventId).</summary>
	public static long LastEventId
	{
		get
		{
			lock (_gate)
			{
				return _events.Count > 0 ? _events[_events.Count - 1].EventId : 0;
			}
		}
	}

	public static List<Event> Snapshot()
	{
		lock (_gate)
		{
			return new List<Event>(_events);
		}
	}

	public static void Reset() => Session.Reset();

	private static bool IsKnownLocked(string sessionId, long eventId)
	{
		for (int i = _events.Count - 1; i >= 0; i--)
		{
			if (_events[i].EventId == eventId && string.Equals(_events[i].SessionId, sessionId, StringComparison.Ordinal))
			{
				return true;
			}
		}
		return false;
	}

	// EventId: старшие 32 бита — инкремент сессии, младшие 32 — номер события.
	// Сортировка по значению = порядок времени, а SessionSerial растёт монотонно,
	// поэтому ID новой сессии всегда больше ID любой предыдущей — этого требует
	// паттерн SnapshotJsonAfter(LastEventId-1)?[0]: новое событие обязано быть
	// больше всех прежних, иначе фильтр `EventId > afterEventId` вернёт протухшее.
	// Сдвиг был 48: сюда влезало только 16 бит serial, и при SessionSerial > 0xFFFF
	// старшие биты обрезались — новая сессия получала ID МЕНЬШЕ предыдущей, и дельта
	// не доходила. 32/32: serial (int) помещается целиком, 4.2e9 событий на сессию
	// недостижимо, а счётчик событий между сессиями не сбрасывается.
	//
	// ПЕРЕЗАПУСК ПРОЦЕССА рвёт обе составляющие: SessionSerial и _nextSeq живут в
	// AppDomain-статике и обнуляются, а хвост летописи восстанавливается из меты
	// со СТАРЫМИ id. Натуральный id новой записи оказывался меньше хвостовых —
	// паттерн SnapshotJsonAfter(LastEventId-1)?[0] рассылал протухшее событие,
	// а фильтр `EventId > afterEventId` терял новые. Поэтому id зажимается снизу границей
	// _maxKnownEventId+1 (ведётся в RecordHost/Apply): уникальность и
	// «новое событие больше всех прежних» важнее битовой схемы.
	private static long BuildEventIdLocked()
	{
		long seq = Interlocked.Increment(ref _nextSeq);
		long serial = MultiplayerState.SessionSerial & 0xFFFFFFFFL;
		long id = (serial << 32) | (seq & 0xFFFFFFFFL);
		if (id <= _maxKnownEventId)
		{
			id = _maxKnownEventId + 1;
		}
		_maxKnownEventId = id;
		return id;
	}

	private static string CurrentActorName()
	{
		try
		{
			int actorPlayerId = MpOpContext.ActorPlayerId;
			if (actorPlayerId != 0)
			{
				var actor = PlayerRegistry.Find(actorPlayerId);
				if (actor != null)
				{
					return actor.Name;
				}
			}
			return MpSettings.DisplayName;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("Chronicle.CurrentActorName", swallowed);
			return "?";
		}
	}

	private static string CurrentActorCompany()
	{
		try
		{
			var actor = MpOpContext.ActorCompany();
			return actor?.Name ?? "";
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("Chronicle.CurrentActorCompany", swallowed);
			return "";
		}
	}

	private static string CurrentActorCompanyGuid()
	{
		try
		{
			return MpOpContext.ActorCompany()?.Guid ?? "";
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("Chronicle.CurrentActorCompanyGuid: MpOpContext.ActorCompany", swallowed);
			return "";
		}
	}
}
