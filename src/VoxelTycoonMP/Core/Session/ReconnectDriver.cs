using System;
using UnityEngine;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Клиент: автоматическое переподключение после потери связи с хостом.
public class ReconnectDriver
{
	private bool _reconnecting;

	private float _reconnectStartedAt;

	private float _reconnectNextAttemptAt;

	private int _reconnectAttempt;

	private bool _reconnectAttemptInFlight;

	// кэш статуса «попытка через N с»: текст меняется только раз в секунду,
	// поэтому собираем его при смене N, а не покадрово (Get с int-аргументом
	// боксит int и аллоцирует params-массив со строкой каждый кадр окна)
	private int _reconnectNextInSecond = -1;

	private string _reconnectNextInText;

	private const float DeadlineSeconds = 120f;

	// Последнее движение вперёд: известие хоста о входе или новые байты мира. Предел считается
	// от него — раньше вход, который шёл дольше 120 с от обрыва, закрывался на ходу
	private float _advancedAt;

	private long _advancedBytes;

	private bool _deadlinePassed;

	public bool IsActive => _reconnecting;

	// Повтор Hello, на который хост не прислал оффер, и пауза после входа,
	// закончившегося сбоем: каждое повторное Hello стоит хосту сохранения мира
	private const float HelloRepeatSeconds = 15f;

	// когда ушёл Hello, на который хост ещё не прислал оффер (0 — такого нет)
	private float _helloSentAt;

	// часы подменяются в тестах (patchtest --player-bugs): Time вне игры недоступен
	internal Func<float> Clock = () => Time.realtimeSinceStartup;

	// Сколько приём мира может стоять без движения (оффер, чанк), прежде чем вход
	// бросается и попытка начинается заново. Выше терпения хоста: тот ждёт до минуты
	// заполненный канал Steam на каждый чанк, и медленная, но живая передача не
	// должна перезапускаться вторым Hello
	private const float JoinSilenceSeconds = 75f;

	// кнопка «Переподключиться» нажата при входе, который не закончился
	private bool _attemptForced;

	// кэш строки ожидания входа (как у «попытка через N с»): пересобирается при смене
	// секунды или статуса приёма
	private int _joinShownSecond = -1;

	private string _joinShownStatus;

	public void OnLinkLost(bool sessionClosedByHost, Action<string> onHostDisconnected)
	{
		// оффер по оборванному соединению уже не придёт
		_helloSentAt = 0f;
		if (sessionClosedByHost)
		{
			// полный teardown в меню: заморозку снимаем сами — HandleHostDisconnected флаг
			// не сбрасывает (это делают вызывающие: GiveUpReconnect/AbortReconnectToMenu),
			// а висящий в SharedState флаг резал бы команды следующей сессии до первого TimeSync
			MultiplayerState.ClientFrozen = false;
			onHostDisconnected("mp_host_closed_session");
		}
		else if (SessionController.State is SessionState.Ready or SessionState.Reconnecting)
		{
			// заморозка остаётся намеренно: мир на паузе всё окно реконнекта, снимут её
			// UnfreezeAfterHostReturn (хост вернулся) либо GiveUpReconnect/AbortReconnectToMenu
			Start();
		}
		else
		{
			// обрыв во время входа — тот же полный teardown в меню, заморозка не нужна
			MultiplayerState.ClientFrozen = false;
			onHostDisconnected(null);
		}
	}

	public void Start()
	{
		if (!_reconnecting)
		{
			NetSession.ResetWorldSeqSeen();
			_reconnecting = true;
			_reconnectStartedAt = Time.realtimeSinceStartup;
			_advancedAt = _reconnectStartedAt;
			_advancedBytes = 0;
			MultiplayerState.ClearHostSignal();
			_reconnectNextAttemptAt = _reconnectStartedAt + 1f;
			_reconnectAttempt = 0;
			_reconnectAttemptInFlight = false;
			_reconnectNextInSecond = -1;
			_deadlinePassed = false;
			_attemptForced = false;
			_joinShownSecond = -1;
			_helloSentAt = 0f;
			SessionController.Transition(SessionRole.Client, SessionState.Reconnecting, "link lost");
			ReconnectOverlay.Open();
			MpLog.Info("RECONNECT: window opened (120s)");
		}
	}

	// Хост уже впускает гостя по отправленному Hello: передаёт сейв или гость грузит мир
	private static bool JoinInProgress => SessionController.State == SessionState.ReceivingCheckpoint
		|| SessionController.State == SessionState.LoadingWorld;

	public void Update(NetSession net)
	{
		if (!_reconnecting)
		{
			return;
		}
		float now = Time.realtimeSinceStartup;
		// дедлайн проверяем ДО ранних возвратов: попытка, начатая у самой
		// границы 120с, не должна растягивать окно на время TCP-коннекта (до 3с) —
		// опоздавший ok=true отправил бы rejoin-Hello уже за границей окна, который
		// следующий кадр всё равно убил бы через GiveUpReconnect
		NoteAdvance(now);
		if (!_deadlinePassed && now - _advancedAt >= DeadlineSeconds)
		{
			CloseAtDeadline();
		}
		// После отправленного Hello хост передаёт сейв. Пока вход идёт и двигается,
		// новые попытки не начинаются: второй Hello с новым nonce перезапускал вход
		// у хоста и рвал передачу — мир, который передаётся дольше ~12 с, не мог
		// переподключиться никогда. Вход, который не двигается, бросается (JoinStuck)
		if (JoinInProgress)
		{
			if (!JoinStuck(now))
			{
				ShowJoin(now);
				return;
			}
			AbandonJoin(now);
		}
		if (_reconnectAttemptInFlight)
		{
			return;
		}
		if (_deadlinePassed && _reconnectNextAttemptAt == float.MaxValue)
		{
			ReconnectOverlay.Current?.SetProgress(ShownSeconds(now), MpStrings.Get("mp_reconnect_timeout"));
			return;
		}
		if (now < _reconnectNextAttemptAt || AwaitingOffer(now))
		{
			ShowWaiting(now);
			return;
		}
		StartAttempt(net, now);
	}

	// 120-с дедлайн: авто-попытки остановлены — тот же путь, что и потеря хоста
	// (снять паузу сессии, почистить состояние, вернуть игрока в меню)
	private void CloseAtDeadline()
	{
		_deadlinePassed = true;
		_reconnectNextAttemptAt = float.MaxValue;
		MpLog.Info("RECONNECT: 120с дедлайн — авто-попытки остановлены, закрываем сессию и выходим в меню");
		ModEntry.GiveUpReconnect();
	}

	// Попытка: поднять транспорт и по живому соединению отправить Hello. Неудача
	// транспорта — следующая попытка с ростом паузы до 10 с
	private void StartAttempt(NetSession net, float now)
	{
		_attemptForced = false;
		_reconnectAttemptInFlight = true;
		int attempt = ++_reconnectAttempt;
		ReconnectOverlay.Current?.SetProgress(ShownSeconds(now), MpStrings.Get("mp_reconnect_trying"));
		net.BeginReconnect(3000, ok =>
		{
			_reconnectAttemptInFlight = false;
			if (!ok)
			{
				if (_deadlinePassed)
				{
					_reconnectNextAttemptAt = float.MaxValue;
				}
				else
				{
					float backoff = Math.Min(10f, (float)Math.Pow(2.0, Math.Min(4, attempt)));
					_reconnectNextAttemptAt = Time.realtimeSinceStartup + backoff + UnityEngine.Random.Range(0f, 0.5f);
				}
			}
			else if (JoinInProgress)
			{
				// оффер по прошлому Hello пришёл, пока восстанавливался транспорт: вход уже идёт
				MpLog.Info("RECONNECT: join already in progress — Hello not repeated");
			}
			else
			{
				MpLog.Info($"RECONNECT: transport up (attempt {attempt}) — rejoin handshake");
				ReconnectOverlay.Current?.SetProgress(ShownSeconds(Time.realtimeSinceStartup),
					MpStrings.Get("mp_reconnect_rejoining"));
				// 15с по умолчанию ставим ДО отправки: catch внутри SendRejoinHello
				// назначает ускоренные 2с, ожидание Steam-билета — 0.5с, и безусловная
				// установка ПОСЛЕ вызова затирала их — при сбое отправки Hello действовала 15-с задержка
				_reconnectNextAttemptAt = Time.realtimeSinceStartup + HelloRepeatSeconds;
				SendRejoinHello(net);
			}
		});
	}

	// Вход не двигается: игрок потребовал новую попытку, либо приём сейва объявил
	// сбой (отказы ставят Progress < 0) или чанки не идут дольше порога.
	// После последнего чанка сбой только локальный (сборка мира, моды, паки): новая
	// попытка повторила бы хосту сохранение и всю передачу тем же результатом —
	// загрузка мира ждёт кнопки
	private bool JoinStuck(float now)
	{
		if (_attemptForced)
		{
			return true;
		}
		return SessionController.State == SessionState.ReceivingCheckpoint
			&& (MultiplayerState.Progress < 0 || now - MultiplayerState.LastProgressAt >= JoinSilenceSeconds);
	}

	// Вход, который не закончился, бросается: сессия снова «переподключается», приём
	// сейва сброшен. Новая попытка приносит новый Hello — хост начинает вход заново.
	// После входа, закончившегося сбоем, пауза как после Hello без оффера; за
	// дедлайном окна повтор только по кнопке
	private void AbandonJoin(float now)
	{
		bool forced = _attemptForced;
		bool failed = MultiplayerState.Progress < 0;
		_attemptForced = false;
		MpLog.Info($"RECONNECT: join abandoned (state {SessionController.State}, progress {MultiplayerState.Progress}, "
			+ $"{now - MultiplayerState.LastProgressAt:F0}s without progress) — the attempt starts over");
		SessionController.Transition(SessionRole.Client, SessionState.Reconnecting, "join abandoned");
		_helloSentAt = 0f;
		ModEntry.AbandonStuckJoin();
		if (forced)
		{
			_reconnectNextAttemptAt = now;
		}
		else if (_deadlinePassed)
		{
			_reconnectNextAttemptAt = float.MaxValue;
		}
		else
		{
			_reconnectNextAttemptAt = failed ? now + HelloRepeatSeconds : now;
		}
	}

	// Ожидание входа: отсчёт окна не останавливается, строка — что делает приём (имя
	// мира, процент) и, если движения нет, сколько его нет
	private void ShowJoin(float now)
	{
		int second = ShownSeconds(now);
		string status = MultiplayerState.StatusText;
		if (second == _joinShownSecond && status == _joinShownStatus)
		{
			return;
		}
		_joinShownSecond = second;
		_joinShownStatus = status;
		float silentFor = now - MultiplayerState.LastProgressAt;
		string stall = MultiplayerState.ProgressBytes == 0
			? MpStrings.Get("mp_ss_preparing")
			: silentFor > 4f ? MpStrings.Get("mp_no_progress", (int)silentFor) : "";
		string phase = string.IsNullOrEmpty(status) ? MpStrings.Get("mp_reconnect_rejoining") : status;
		ReconnectOverlay.Current?.SetProgress(second, stall.Length == 0 ? phase : $"{phase} · {stall}");
	}

	// Ожидание следующей попытки: строка пересобирается только при смене секунды; между
	// сменами передаётся тот же экземпляр — SetProgress сравнивает фазы быстро и без аллокаций
	private void ShowWaiting(float now)
	{
		if (AwaitingOffer(now))
		{
			// хост сам говорит, что делает: ждёт разрешения, очередь, готовит мир
			ReconnectOverlay.Current?.SetProgress(ShownSeconds(now),
				MultiplayerState.HostSignalAge < HelloRepeatSeconds && !string.IsNullOrEmpty(MultiplayerState.StatusText)
					? MultiplayerState.StatusText
					: MpStrings.Get("mp_reconnect_rejoining"));
			return;
		}
		int nextIn = (int)Math.Max(0f, _reconnectNextAttemptAt - now);
		if (nextIn != _reconnectNextInSecond)
		{
			_reconnectNextInSecond = nextIn;
			_reconnectNextInText = MpStrings.Get("mp_reconnect_next_in", nextIn);
		}
		ReconnectOverlay.Current?.SetProgress(ShownSeconds(now), _reconnectNextInText);
	}

	public void SendRejoinHello(NetSession net)
	{
		if (ModEntry.RefuseIfReleaseBlocked())
		{
			// заблокированный релиз: rejoin запрещён — тот же полный выход, что и при
			// 120-с дедлайне (GiveUpReconnect: снять ClientFrozen, Stop, закрыть окно,
			// teardown в меню). Один только Stop() оставлял ReconnectOverlay висеть
			// с застывшим статусом, а ClientFrozen — висеть в SharedState до первого
			// TimeSync следующей сессии
			MpLog.Info("RECONNECT: релиз заблокирован — rejoin запрещён, закрываю сессию");
			ModEntry.GiveUpReconnect();
			return;
		}
		// Как обычный вход (join-поток ждёт WaitForTicket(5000)), не сериализуем Hello
		// с неготовым билетом: null в SteamAuthTicket — Verdict.Failed у хоста со Steam
		// («steam_auth_failed»). Но WaitForTicket тут нельзя — мы на главном потоке,
		// и спин-ожидание остановило бы SteamAPI.RunCallbacks, без которого колбэк
		// билета не приходит вовсе; поэтому ждём покадрово: +0.5с до новой попытки
		// (при живом транспорте BeginReconnect сразу даёт ok=true), предел — те же
		// 120с окна (а зависший запрос билета сам обозначается меткой сбоя по 10-с
		// таймауту — её снимает TakeTicketFailure). Без Steam (steamId == 0) и при сбое билета
		// не ждём: null-тикет —
		// норма для не-Steam хоста, а сорвавшийся запрос перезапустит следующая попытка.
		// Билет изымается при отправке Hello: повторный Hello ждёт новый билет те же 0,5с
		ulong steamId = SteamIdentity.SteamId64;
		// Сорвавшийся запрос билета Hello не задерживает: метка сбоя снимается ДО нового запроса
		// (иначе RequestTicket ставил и тут же гасил её), а без билета Hello уходит сейчас —
		// для хоста без Steam такой билет и есть норма; новая попытка запросит билет заново
		if (steamId != 0 && !SteamIdentity.TakeTicketFailure())
		{
			SteamIdentity.RequestTicket();
			if (!SteamIdentity.TicketReady && !SteamIdentity.TakeTicketFailure())
			{
				_reconnectNextAttemptAt = Time.realtimeSinceStartup + 0.5f;
				return;
			}
		}
		try
		{
			MultiplayerState.JoinAttemptId = Guid.NewGuid().ToString("N");
			PendingCommands.Abandon();
			MultiplayerState.RegenerateClientJoinNonce();
			MultiplayerState.JoinCancelled = false;
			net.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.Hello,
				ProtocolVersion = MpLog.Version,
				BuildId = MpLog.BuildId,
				GameVersion = ModCompatibility.GameVersion(),
				ReleaseWatermark = VoxelTycoonMP.Net.ReleaseWatermark.Value,
				AssemblyHash = AntiTamper.OwnHashHexForHello(),
				SteamId = steamId,
				SteamAuthTicket = SteamIdentity.TakeTicket(),
				PlayerIdentityGuid = MpSettings.IdentityGuid,
				PlayerName = MpSettings.DisplayName,
				JoinNonce = MultiplayerState.ClientJoinNonce,
				JoinAttemptId = MultiplayerState.JoinAttemptId,
				HasWorldPieces = SaveSync.HoldsWorldPieces
			}));
			NoteHelloSent();
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendRejoinHello failed: {ex.Message}");
			_reconnectNextAttemptAt = Time.realtimeSinceStartup + 2f;
		}
	}

	public void Stop()
	{
		_reconnecting = false;
		_reconnectAttemptInFlight = false;
		_attemptForced = false;
	}

	internal void NoteHelloSent()
	{
		_helloSentAt = Clock();
	}

	// Хост получил Hello и сохраняет мир, держит гостя в очереди или ждёт решения хозяина:
	// пока он об этом сообщает, оффер ещё в пути
	private bool AwaitingOffer(float now)
	{
		return _helloSentAt > 0f && !JoinInProgress
			&& (now - _helloSentAt < HelloRepeatSeconds || HostSignalAge() < HelloRepeatSeconds);
	}

	// подменяется в тестах вместе с часами
	internal Func<double> HostSignalAge = () => MultiplayerState.HostSignalAge;

	private void NoteAdvance(float now)
	{
		if (JoinInProgress && MultiplayerState.ProgressBytes > _advancedBytes
			|| _helloSentAt > 0f && !JoinInProgress && HostSignalAge() < 1.0)
		{
			_advancedAt = now;
		}
		_advancedBytes = JoinInProgress ? MultiplayerState.ProgressBytes : 0;
	}

	// Отсчёт в окне — сколько осталось до предела, поэтому тоже от последнего движения
	private int ShownSeconds(float now)
	{
		return (int)(now - _advancedAt);
	}

	// Кнопка «Переподключиться»: попытка начинается сразу — и тогда, когда вход уже
	// идёт, но не двигается (такой вход бросается на следующем кадре). Пока хост готовит
	// мир по прошлому Hello, кнопка его не повторяет: второй оффер приходил посреди
	// скачивания, гость выбрасывал полученное, а повторный запрос мира хост отклонял
	public bool RequestNow()
	{
		float now = Clock();
		if (AwaitingOffer(now))
		{
			return false;
		}
		_reconnectNextAttemptAt = now;
		if (JoinInProgress)
		{
			_attemptForced = true;
		}
		return true;
	}

	// Хост ожил без реджойна — TimeSync пришёл по живому соединению (обычно ложная
	// тревога сторожа тишины: хост грузил сейв или лагал); UnfreezeAfterHostReturn
	// зовёт это вместо Stop. Один Stop не вернул бы состояние: единственный путь в
	// Ready — AnnounceClientReady по завершении загрузки мира, и клиент застревал
	// бы в Reconnecting до конца сессии (CanSubmitCommands=false — заблокированы все
	// инструменты, сторож тишины больше не перевооружается). Гейт по текущему
	// Reconnecting: начавшийся реджойн (SaveOffer уже перевёл в ReceivingCheckpoint/
	// LoadingWorld) и закрытое окно состояние не трогаем — там Ready вернёт
	// AnnounceClientReady
	public void OnHostReturned()
	{
		if (_reconnecting && SessionController.State == SessionState.Reconnecting)
		{
			SessionController.Transition(SessionRole.Client, SessionState.Ready, "host returned");
		}
		Stop();
	}
}
