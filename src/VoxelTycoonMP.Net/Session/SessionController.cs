using System;

namespace VoxelTycoonMP.Net;

// Роль и состояние сессии (одиночная игра, хост, клиент; подключение, загрузка, игра) с проверкой допустимых переходов.
public static class SessionController
{
	private static readonly string KeyRoleState = "VTMP.Session.RoleState";

	// оба перечисления идут подряд с нуля
	private static readonly int RoleCount = Enum.GetValues(typeof(SessionRole)).Length;

	private static readonly int StateCount = Enum.GetValues(typeof(SessionState)).Length;

	private static readonly string KeyGeneration = "VTMP.Session.Generation";

	private static readonly string KeyIntentId = "VTMP.Session.HostIntentId";

	private static readonly string KeyIntentMode = "VTMP.Session.HostIntentMode";

	private static readonly string KeyIntentAt = "VTMP.Session.HostIntentAt";

	private static readonly string KeyLoadAttemptId = "VTMP.Session.LoadAttemptId";

	private static readonly string KeyLoadAttemptAt = "VTMP.Session.LoadAttemptAt";

	// Пара роль/состояние лежит в ОДНОМ слоте и пишется одной атомарной записью
	// (Set атомарен для одной ячейки, но не для группы слотов): раздельные записи
	// позволяли читателю без Gate увидеть «новая Role + старое State» посреди Transition.
	// Значение — упакованный в int код «(int)role << 8 | (int)state», а НЕ кортеж енумов:
	// ValueTuple<SessionRole, SessionState> — закрытый дженерик над типами ЭТОЙ сборки,
	// поэтому вторая копия сборки (меню/мир) не проходит проверку is по СВОИМ енумам
	// и молча читала fallback (Off, Solo); int одинаков у всех копий, как и остальные слоты.
	private static (SessionRole Role, SessionState State) ReadRoleState()
	{
		if (SharedState.Raw(KeyRoleState) is int packed)
		{
			int role = (packed >> 8) & 0xFF;
			int state = packed & 0xFF;
			// спрашивают десятки раз за кадр: Enum.IsDefined каждый раз искал бы имя через отражение
			if (role < RoleCount && state < StateCount)
			{
				return ((SessionRole)role, (SessionState)state);
			}
		}
		return (SessionRole.Off, SessionState.Solo);
	}

	public static SessionRole Role => ReadRoleState().Role;

	public static SessionState State => ReadRoleState().State;

	public static int Generation
	{
		get => SharedState.Get<int>(KeyGeneration);
		private set
		{
			SharedState.Set(KeyGeneration, value);
		}
	}

	// именованная блокировка, общая для всех копий сборки — сериализует Transition
	// (создание одного объекта на процесс — SharedState.Gate)
	private static object Gate => SharedState.Gate("VTMP.Session.Gate");

	public static bool CanSubmitCommands
	{
		get
		{
			var (role, state) = ReadRoleState();
			if (role != SessionRole.Host || state != SessionState.Hosting)
			{
				if (role == SessionRole.Client)
				{
					return state == SessionState.Ready;
				}
				return false;
			}
			return true;
		}
	}

	public static bool CanAdvertise
	{
		get
		{
			var (role, state) = ReadRoleState();
			if (role == SessionRole.Host)
			{
				return state == SessionState.Hosting;
			}
			return false;
		}
	}

	public static bool IsClientReplica => Role == SessionRole.Client;

	public static bool CanSaveAuthoritativeWorld
	{
		get
		{
			var (role, state) = ReadRoleState();
			if (role == SessionRole.Host)
			{
				return state == SessionState.Hosting;
			}
			return false;
		}
	}

	public static bool HasHostIntent => SharedState.Raw(KeyIntentId) != null;

	public static long HostIntentAt => SharedState.Get<long>(KeyIntentAt);

	public static long LoadAttemptAt => SharedState.Get<long>(KeyLoadAttemptAt);

	public static void Transition(SessionRole newRole, SessionState newState, string reason)
	{
		lock (Gate)
		{
			var (role, currentState) = ReadRoleState();
			if (role != newRole || currentState != newState)
			{
				if (!IsValidCombination(newRole, newState))
				{
					// не бросаем (менять поведение точек перехода рискованно), но громко фиксируем
					MpLog.Error($"SESSION_TRANSITION INVALID combo: {newRole}/{newState} ({reason ?? "?"}) — проверь вызывающий код");
				}
				// одна атомарная запись пары (упакована в copy-agnostic int — см. ReadRoleState)
				// — читатели Role/State без Gate не видят смешанной комбинации
				// (например Host/Solo) между двумя записями
				SharedState.Set(KeyRoleState, ((int)newRole << 8) | (int)newState);
				Generation++;
				MpLog.Info(
					$"SESSION_TRANSITION {role}/{currentState} -> {newRole}/{newState} "
						+ $"gen={Generation}{(string.IsNullOrEmpty(reason) ? "" : $" ({reason})")}");
				if (newRole == SessionRole.Off && newState == SessionState.Solo)
				{
					// системно, для ВСЕХ путей выхода (EndHosting и AttachSession-обходы
					// раньше пропускали ResetToSolo и не чистили MpTaint)
					MpTaint.Reset();
				}
			}
		}
	}

	private static bool IsValidCombination(SessionRole role, SessionState state)
	{
		switch (role)
		{
			case SessionRole.Off:
				return state == SessionState.Solo;
			case SessionRole.Host:
				return state is SessionState.HostStarting or SessionState.Hosting or SessionState.HostClosing;
			case SessionRole.Client:
				// Reconnecting — законное состояние клиента (ReconnectDriver переводит в него
				// при обрыве); раньше каждый обрыв писал SESSION_TRANSITION INVALID
				return state is SessionState.Connecting
					or SessionState.ReceivingCheckpoint
					or SessionState.LoadingWorld
					or SessionState.Ready
					or SessionState.Reconnecting;
			default:
				return false;
		}
	}

	public static void SetHostIntent(string mode)
	{
		// три слота пишутся атомарно относительно Clear/Consume — иначе читатель
		// видел гибрид старого и нового интента
		lock (AppDomain.CurrentDomain)
		{
			SharedState.Set(KeyIntentId, Guid.NewGuid().ToString("N"));
			SharedState.Set(KeyIntentMode, mode ?? "coop");
			SharedState.Set(KeyIntentAt, DateTime.UtcNow.Ticks);
		}
		MpLog.Info($"SESSION HostIntent set: mode={mode ?? "coop"}");
	}

	public static void ClearHostIntent(string reason)
	{
		lock (AppDomain.CurrentDomain)
		{
			if (SharedState.Raw(KeyIntentId) != null)
			{
				MpLog.Info($"SESSION HostIntent cleared ({reason})");
			}
			SharedState.Set(KeyIntentId, null);
			SharedState.Set(KeyIntentMode, null);
			SharedState.Set(KeyIntentAt, null);
		}
	}

	public static void RecordLoadAttempt()
	{
		SharedState.Set(KeyLoadAttemptId, Guid.NewGuid().ToString("N"));
		SharedState.Set(KeyLoadAttemptAt, DateTime.UtcNow.Ticks);
	}

	public static string ConsumeHostIntent()
	{
		// read-check-clear под тем же локом, что Set/Clear: без него SetHostIntent,
		// вставший между чтением и очисткой, стирался как «consumed»
		lock (AppDomain.CurrentDomain)
		{
			if (SharedState.Raw(KeyIntentId) == null)
			{
				return null;
			}
			object data = SharedState.Raw(KeyIntentAt);
			string mode = SharedState.Get<string>(KeyIntentMode) ?? "coop";
			if (data is long setAtTicks && DateTime.UtcNow.Ticks - setAtTicks > TimeSpan.FromHours(1.0).Ticks)
			{
				ClearHostIntent("stale");
				return null;
			}
			if (data is not long intentAt || LoadAttemptAt < intentAt)
			{
				ClearHostIntent("no load attempt after intent");
				return null;
			}
			ClearHostIntent("consumed");
			MpLog.Info($"SESSION HostIntent consumed: mode={mode}");
			return mode;
		}
	}

	public static void ResetToSolo(string reason)
	{
		// VT205-20: любой уход в соло (Tainted, ReloadGame, игровое меню, конец
		// хостинга) гасит общий лог и выбрасывает его очередь. Раньше очистка была
		// только в ResetStaticSessionState, а эти пути её обходили — строки прошлой
		// сессии уходили новому хосту/гостям.
		MpLog.DisableShareAndClear();
		ClearHostIntent(reason);
		Transition(SessionRole.Off, SessionState.Solo, reason);
		// вне сессии клиент не может быть заморожен: иначе флаг из SharedState режет
		// команды следующей сессии до первого TimeSync
		MultiplayerState.ClientFrozen = false;
		// выход в меню/новая сессия снимает taint-блокировку прошлого мира
		MpTaint.Reset();
	}
}
