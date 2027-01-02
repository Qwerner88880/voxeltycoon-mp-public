using System;
using System.Collections.Concurrent;

namespace VoxelTycoonMP.Net;

// Состояние сессии, общее для всех загруженных копий сборки мода: личность игрока, счётчики операций, очередь действий для главного потока.
public static class MultiplayerState
{
	private static readonly string KeyStatusText = "VTMP.StatusText";

	private static readonly string KeyProgress = "VTMP.Progress";

	private static readonly string KeySelectedSave = "VTMP.SelectedSaveFilename";

	private static readonly string KeyMainThreadActions = "VTMP.MainThreadActions";

	private static readonly string KeyJoinReplay = "VTMP.JoinReplay";

	// лок для AppDomain-shared счётчиков сам обязан быть AppDomain-shared —
	// обычный static даёт каждой копии сборки свой объект лока, AllocPeerKey()
	// может выдать один и тот же ключ двум пирам. Создание одного объекта на процесс —
	// SharedState.Gate (double-checked под локом на AppDomain.CurrentDomain).
	private static object CounterGate => SharedState.Gate("VTMP.CounterGate");

	public static string SessionId => GetStringOrNew("VTMP.SessionId");

	/// <summary>Порядковый номер сессии в процессе (для Chronicle.EventId: события
	/// разных сессий не пересекаются по ID; инкремент при каждом первом обращении новой
	/// сессии). AppDomain-слот — общее состояние между копиями сборки.</summary>
	public static int SessionSerial => GetOrBumpSessionSerial();

	private static int GetOrBumpSessionSerial()
	{
		lock (AppDomain.CurrentDomain)
		{
			object data = SharedState.Raw("VTMP.SessionSerial.Sid");
			string sessionId = SessionId;
			if (data is ValueTuple<string, int> valueTuple && string.Equals(valueTuple.Item1, sessionId, StringComparison.Ordinal))
			{
				return valueTuple.Item2;
			}
			int serial = SharedState.Get<int>("VTMP.SessionSerial.Next") + 1;
			SharedState.Set("VTMP.SessionSerial.Next", serial);
			SharedState.Set("VTMP.SessionSerial.Sid", new ValueTuple<string, int>(sessionId, serial));
			return serial;
		}
	}

	public static bool ClientFrozen
	{
		get => SharedState.Get<bool>("VTMP.ClientFrozen");
		set => SharedState.Set("VTMP.ClientFrozen", value);
	}

	public static string WorldInstanceId
	{
		get => SharedState.Get<string>("VTMP.WorldInstanceId");
		set => SharedState.Set("VTMP.WorldInstanceId", value);
	}

	public static long LastCheckpointId
	{
		get => SharedState.Get<long>("VTMP.LastCheckpointId");
		set => SharedState.Set("VTMP.LastCheckpointId", value);
	}

	public static long LastSavedWorldSeq
	{
		get => SharedState.Get<long>("VTMP.LastSavedWorldSeq");
		set => SharedState.Set("VTMP.LastSavedWorldSeq", value);
	}

	public static string ClientWorldInstanceId
	{
		get => SharedState.Get<string>("VTMP.ClientWorldInstanceId");
		set => SharedState.Set("VTMP.ClientWorldInstanceId", value);
	}

	public static string ClientJoinNonce => GetStringOrNew("VTMP.ClientJoinNonce");

	/// <summary>Клиентский кэш мира для «мгновенного» реконнекта отключён: мир клиента нигде не
	/// хранится между входами, любой вход — свежая передача от хоста. Выключенная ветка сверяла
	/// кэш по WorldSeq — версии мира на момент снятия копии (CachedSaveWorldSeq): совпал с
	/// текущим у хоста — содержимое идентично, передача не нужна.</summary>
	public const bool ClientCacheEnabled = false;

	public static string CachedSaveFilename
	{
		get => SharedState.Get<string>("VTMP.SaveCache.Filename");
		set => SharedState.Set("VTMP.SaveCache.Filename", value);
	}

	public static string CachedSaveHash
	{
		get => SharedState.Get<string>("VTMP.SaveCache.Hash");
		set => SharedState.Set("VTMP.SaveCache.Hash", value);
	}

	public static long CachedSaveWorldSeq
	{
		get => SharedState.Get<long>("VTMP.SaveCache.WorldSeq");
		set => SharedState.Set("VTMP.SaveCache.WorldSeq", value);
	}

	public static void RegenerateClientJoinNonce()
	{
		// nonce одноразовый на попытку входа: повторное использование между заходами
		// обесценивает защиту от повторного воспроизведения Hello.
		// Счётчик операций обнуляется в том же месте: хост ключует поток операций по
		// nonce и при его смене снимает осиротевший поток (rejoin идёт по этому пути,
		// не через ResetIdentity), поэтому нумерация обязана начинаться с новым nonce —
		// иначе первая же команда после реконнекта придёт в пустой поток с seq>1
		SharedState.Set("VTMP.ClientJoinNonce", Guid.NewGuid().ToString("N"));
		ResetClientOpSeq();
	}

	public static void ResetIdentity()
	{
		// дисконнект: SessionId/MyPlayerId/nonce не должны переживать сессию
		// (SessionId/nonce перегенерируются при следующем обращении).
		// Нумерация команд — часть той же пары: поток операций хоста ключуется nonce
		// и снимается вместе с сессией, счётчик обязан обнуляться в тот же момент —
			// иначе следующий вход продолжит нумерацию прошлого входа в уже чистом потоке,
			// а сброс «после первых TimeSync» резал бы номера, уже записанные хостом
			// (гонка RouteEditSync-вспышки входа у гостя)
		SharedState.Set("VTMP.SessionId", null);
		SharedState.Set("VTMP.MyPlayerId", null);
		SharedState.Set("VTMP.UnansweredBeforeRejoin", null);
		SharedState.Set("VTMP.ClientJoinNonce", null);
		// мир прошлого хоста: команды до первого TimeSync уходили бы новому хосту с чужим
		// идентификатором, и он отклонял бы их как «команда из чужого мира»
		ClientWorldInstanceId = null;
		ClientWorldSeq = 0;
		ResetClientOpSeq();
	}

	public static long ClientWorldSeq
	{
		get => SharedState.Get<long>("VTMP.ClientWorldSeq");
		set => SharedState.Set("VTMP.ClientWorldSeq", value);
	}

	public static long ProgressBytes
	{
		get => SharedState.Get<long>("VTMP.ProgressBytes");
		set => SharedState.Set("VTMP.ProgressBytes", value);
	}

	public static long TotalBytes
	{
		get => SharedState.Get<long>("VTMP.TotalBytes");
		set => SharedState.Set("VTMP.TotalBytes", value);
	}

	public static float LastProgressAt
	{
		get => SharedState.Get<float>("VTMP.LastProgressAt");
		set => SharedState.Set("VTMP.LastProgressAt", value);
	}

	// Сообщение, которое ждёт следующей сцены: тост в сцене мира гибнет при смене сцены,
	// идущей в той же стеке вызова (закрытие партии с чекпоинтом). Показывает и снимает
	// первая сцена, которая может показать, — меню (MainMenuEntry) или новый мир
	public static string PendingNotice
	{
		get => SharedState.Get<string>("VTMP.PendingNotice");
		set => SharedState.Set("VTMP.PendingNotice", value);
	}

	public static string TakePendingNotice()
	{
		string pending = PendingNotice;
		if (pending != null)
		{
			PendingNotice = null;
		}
		return pending;
	}

	// Последнее известие хоста о входе, в секундах монотонных часов процесса: пишет поток pump,
	// читает поток входа из другой копии сборки
	private static readonly string KeyHostSignal = "VTMP.JoinHostSignalAt";

	private static readonly string KeyHostSignals = "VTMP.JoinHostSignals";

	/// <summary>Хост дал о себе знать (JoinStatus).</summary>
	public static void NoteHostSignal()
	{
		SharedState.Set(KeyHostSignals, HostSignals + 1);
		SharedState.Set(KeyHostSignal, MonotonicSeconds());
	}

	/// <summary>Запрос входа отправлен: ждать известия — с этой минуты. Само по себе не известие.</summary>
	public static void RestartHostSignalAge()
	{
		SharedState.Set(KeyHostSignal, MonotonicSeconds());
	}

	/// <summary>Сколько известий о входе пришло за всё время (сравнивают изменение).</summary>
	public static int HostSignals => SharedState.Get<int>(KeyHostSignals);

	/// <summary>Сколько секунд от хоста нет известий о входе; без единого известия — бесконечность.</summary>
	public static double HostSignalAge => SharedState.Raw(KeyHostSignal) is double at
		? MonotonicSeconds() - at
		: double.PositiveInfinity;

	public static void ClearHostSignal()
	{
		SharedState.Set(KeyHostSignal, null);
	}

	internal static double MonotonicSeconds()
	{
		return System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
	}

	public static string JoinAttemptId
	{
		get => SharedState.Get<string>("VTMP.JoinAttemptId");
		set => SharedState.Set("VTMP.JoinAttemptId", value);
	}

	public static string ReconnectMenuHost
	{
		get => SharedState.Get<string>("VTMP.ReconnectMenuHost");
		set => SharedState.Set("VTMP.ReconnectMenuHost", value);
	}

	public static string ResumeHostSlot
	{
		get => SharedState.Get<string>("VTMP.ResumeHostSlot");
		set => SharedState.Set("VTMP.ResumeHostSlot", value);
	}

	public static float ReconnectMenuUntil
	{
		get => SharedState.Get<float>("VTMP.ReconnectMenuUntil");
		set => SharedState.Set("VTMP.ReconnectMenuUntil", value);
	}

	public static bool JoinCancelled
	{
		get => SharedState.Get<bool>("VTMP.JoinCancelled");
		set => SharedState.Set("VTMP.JoinCancelled", value);
	}

	public static bool ExitAfterLoad
	{
		get => SharedState.Get<bool>("VTMP.ExitAfterLoad");
		set => SharedState.Set("VTMP.ExitAfterLoad", value);
	}

	public static string LastVerifiedSave
	{
		get => SharedState.Get<string>("VTMP.LastVerifiedSave");
		set => SharedState.Set("VTMP.LastVerifiedSave", value);
	}

	public static int MyPlayerId
	{
		get => SharedState.Get<int>("VTMP.MyPlayerId");
		set => SharedState.Set("VTMP.MyPlayerId", value);
	}

	public static bool JoinReplay
	{
		get => SharedState.Get<bool>(KeyJoinReplay);
		set => SharedState.Set(KeyJoinReplay, value);
	}

	public static string SelectedSaveFilename
	{
		get => SharedState.Get<string>(KeySelectedSave);
		set => SharedState.Set(KeySelectedSave, value);
	}

	public static string StatusText
	{
		get => SharedState.Get<string>(KeyStatusText);
		set => SharedState.Set(KeyStatusText, value);
	}

	public static int Progress
	{
		get
		{
			object data = SharedState.Raw(KeyProgress);
			if (data is int)
			{
				return (int)data;
			}
			return -1;
		}
		set => SharedState.Set(KeyProgress, value);
	}

	public static string LastMpSaveFilename
	{
		get => SharedState.Get<string>("VTMP.LastMpSave");
		set => SharedState.Set("VTMP.LastMpSave", value);
	}

	public static string LastMpSaveHash
	{
		get => SharedState.Get<string>("VTMP.LastMpSaveHash");
		set => SharedState.Set("VTMP.LastMpSaveHash", value);
	}

	// Версии хоста, как он их назвал при этом входе (SideVersions): игра и сборка мода
	public static string HostGameVersion
	{
		get => SharedState.Get<string>("VTMP.HostGameVersion");
		set => SharedState.Set("VTMP.HostGameVersion", value);
	}

	public static string HostBuildId
	{
		get => SharedState.Get<string>("VTMP.HostBuildId");
		set => SharedState.Set("VTMP.HostBuildId", value);
	}

	// Снимок мира хоста из последнего оффера (WorldCheck) — его сверяет копия мода, созданная
	// уже в загруженном мире
	public static string HostWorldCheck
	{
		get => SharedState.Get<string>("VTMP.HostWorldCheck");
		set => SharedState.Set("VTMP.HostWorldCheck", value);
	}

	// Мир уже скачивался заново, потому что загрузился не таким, как у хоста
	/// <summary>Гость: действия, на которые хост не успел ответить до обрыва связи.</summary>
	public static int UnansweredBeforeRejoin
	{
		get => SharedState.Get<int>("VTMP.UnansweredBeforeRejoin");
		set => SharedState.Set("VTMP.UnansweredBeforeRejoin", value);
	}

	public static bool WorldDownloadedAgain
	{
		get => SharedState.Get<bool>("VTMP.WorldDownloadedAgain");
		set => SharedState.Set("VTMP.WorldDownloadedAgain", value);
	}

	public static string PendingNetSavePath
	{
		get => SharedState.Get<string>("VTMP.PendingNetSavePath");
		set => SharedState.Set("VTMP.PendingNetSavePath", value);
	}

	public static ConcurrentQueue<Action> MainThreadActions
	{
		get
		{
			var domain = AppDomain.CurrentDomain;
			if (domain.GetData(KeyMainThreadActions) is ConcurrentQueue<Action> slotQueue)
			{
				return slotQueue;
			}
			// typeof(MultiplayerState) — свой Type у каждой копии сборки: лок не общий.
			// AppDomain.CurrentDomain — единственный объект, общий для всех копий.
			lock (AppDomain.CurrentDomain)
			{
				if (domain.GetData(KeyMainThreadActions) is ConcurrentQueue<Action> raced)
				{
					return raced;
				}
				var created = new ConcurrentQueue<Action>();
				domain.SetData(KeyMainThreadActions, created);
				return created;
			}
		}
	}

	public static int JoiningPeerKey
	{
		get => SharedState.Get<int>("VTMP.JoiningPeerKey");
		set => SharedState.Set("VTMP.JoiningPeerKey", value);
	}

	public static long NextClientOpSeq()
	{
		lock (CounterGate)
		{
			long nextSequence = SharedState.Get<long>("VTMP.ClientOpSeq") + 1;
			SharedState.Set("VTMP.ClientOpSeq", nextSequence);
			return nextSequence;
		}
	}

	// private: единственный вызов — ResetIdentity этого же типа (поток операций хоста
	// ключуется nonce и снимается вместе с ним, счётчик живёт ровно столько, сколько nonce)
	private static void ResetClientOpSeq()
	{
		// тот же лок, что у NextClientOpSeq: иначе гонка сброса с инкрементом
		// может потерять сброс (прочитали старое — записали инкремент)
		lock (CounterGate)
		{
			SharedState.Set("VTMP.ClientOpSeq", 0);
		}
	}

	public static int AllocPeerKey()
	{
		lock (CounterGate)
		{
			int nextPeerKey = SharedState.Get<int>("VTMP.PeerKeyCounter") + 1;
			SharedState.Set("VTMP.PeerKeyCounter", nextPeerKey);
			return nextPeerKey;
		}
	}

	private static string GetStringOrNew(string key)
	{
		if (SharedState.Raw(key) is string { Length: > 0 } existingValue)
		{
			return existingValue;
		}
		// read-check-generate-write под общим локом: при гонке первого доступа из двух
		// копий сборки иначе получались расходящиеся значения (последний SetData выигрывал)
		lock (AppDomain.CurrentDomain)
		{
			if (SharedState.Raw(key) is string { Length: > 0 } lockedValue)
			{
				return lockedValue;
			}
			string newValue = Guid.NewGuid().ToString("N");
			SharedState.Set(key, newValue);
			return newValue;
		}
	}

	public static void RunOnMainThread(Action action)
	{
		MainThreadActions.Enqueue(action);
	}

	public static void PumpMainThreadActions()
	{
		while (MainThreadActions.TryDequeue(out var action))
		{
			MpLog.Dbg("PumpMainThreadActions: running a queued action.");
			try
			{
				action();
			}
			catch (Exception ex)
			{
				MpLog.Error($"Main-thread action failed: {ex}");
			}
		}
	}
}
