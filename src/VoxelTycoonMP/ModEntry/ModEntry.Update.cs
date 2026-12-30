using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

internal enum HostCommandGateVerdict
{
	Allowed,
	PayloadOverCap,
	ForeignWorld
}

// Кадровый насос: OnUpdate (drain inbox'ов), health-логи, побочные тики (UI/автосейв/хоткеи), бинарный груз.
public partial class ModEntry
{
	private readonly CitySync _citySync = new();

	private float _lastTimeSyncHeartbeat;


	private float _lastHostRxAt = -1f;

	private bool _tempNetSaveCleaned;

	private static int _versionSyncCounter;

	private static float _lastPosHealthLogAt;

	private static int _hcG0;

	private static int _hcG1;

	private static int _hcG2;

	// кадры окна HOST HEALTH (FPS хоста ограничивает частоту отправки позиций:
	// UpdateHost зовётся раз в кадр) и прошлая отметка счётчика пакетов позиций
	private static int _hostHealthFrames;

	private static long _hcPosQueuedLast;

	private static int _hostPumpMaxBatch;

	private static float _lastHostHealthLogAt;

	// переиспользуемые буферы FlushGhostRelay (хост, 10 Гц, только главный поток —
	// метод зовётся из OnUpdate): без них каждый флеш аллоцировал бы свежую копию
	// словаря-призраков и List<string> на каждого пира — мелкий мусор в кадровом пути
	private static readonly List<KeyValuePair<int, string>> _ghostRelayFlushBatch = new();

	private static readonly List<string> _ghostRelayPeerGhosts = new();

	// переиспользуемое сообщение мостика бинарного груза (клиент, только главный
	// поток — HandleCargoBinary зовётся из TickClientStreams): без него каждый
	// бинарный пакет груза собирал бы свежий NetMessage с 6–9 массивами, а батчи
	// идут почти каждым кадром хоста (FlushHost без частотного гейта)
	private static NetMessage _cargoBatchMessage;

	private float _nextPlayersSync;

	private float _nextHostPingProbe;

	private float _nextAutosaveCheck;

	private float _lastAutosaveAt;

	// живой прогон (мировая копия): моменты старта и готовности гостя, последнего сердцебиения
	// и скриншота, сглаженная частота кадров, отметка выставленной скорости мира, машина,
	// за которой держится камера, и момент последней попытки её выбрать
	private float _liveTestWorldAt = -1f;

	private float _liveTestGuestReadyAt = -1f;

	private float _liveTestBeatAt;

	private float _liveTestShotAt;

	private float _liveTestFramesPerSecond;

	private bool _liveTestSpeedSet;

	// дистанция камеры за машиной прогона: поезд в кадре целиком, обзор широкий
	private const float LiveTestFollowDistance = 90f;

	// сколько секунд неподвижности машины терпим, прежде чем камера сменит объект
	private const float LiveTestFollowStallSeconds = 3f;

	private VoxelTycoon.Tracks.Vehicle _liveTestFollowed;

	private float _liveTestFollowStalledSeconds;

	private int _liveTestReFollows;

	private float _liveTestFollowAt;

	// Драйвер сценария прогона: экземпляр (не static) — состояние не переживает смену мира и не
	// попадает в храповик статического состояния
	private LiveTestScript _liveTestScript;

	// LogShare-куски, пришедшие гостю до создания его драйвера: действие хоста может быть записано
	// раньше, чем у гостя загрузится мир. Без буфера строки LIVETEST-ACTION терялись бы без следа
	// и вердикт судил бы о загрузке гостя как о пропавшей доставке
	private readonly List<(string Text, bool History)> _liveTestPendingShareChunks = new();

	private sealed class LogShareState
	{
		public float NextAt;
	}

	private static readonly SessionData<LogShareState> LogShare = new();

	// Кадр мода приходил хотя бы раз после загрузки этого мира (см. ModManagerGuard)
	private bool _updatesSeen;

	private string _lastFrameError;

	private float _lastFrameErrorAt;

	protected override void OnUpdate()
	{
		_updatesSeen = true;
		try
		{
			RunFrame();
		}
		catch (Exception ex)
		{
			// игра тоже только записала бы его, но в свой Player.log: в присланных логах мода сбой
			// кадра был не виден вовсе
			NoteFrameError(ex);
		}
	}

	private void NoteFrameError(Exception error)
	{
		string text = $"{error.GetType().Name}: {error.Message}";
		if (text == _lastFrameError && Time.unscaledTime - _lastFrameErrorAt < 60f)
		{
			return;
		}
		_lastFrameError = text;
		_lastFrameErrorAt = Time.unscaledTime;
		MpLog.Error($"OnUpdate: сбой кадра (повторы того же — раз в минуту): {error}");
	}

	private void RunFrame()
	{
		TickOutsideSession();
		if (LiveTest.Active)
		{
			TickLiveTest();
		}
		if (Net == null || SessionController.Role == SessionRole.Off)
		{
			return;
		}
		if (!Net.IsHost && ClientLinkLost())
		{
			return;
		}
		if (_reconnect.IsActive)
		{
			_reconnect.Update(Net);
		}
		if (Net == null)
		{
			// GiveUpReconnect синхронно завершает сессию (Net=null) —
			// следующая строка кадра обращалась к мёртвому Net (NRE каждый отказ)
			return;
		}
		TickSessionSyncs();
		if (!Net.IsHost)
		{
			TickClientStreams();
		}
		else
		{
			LogPosHealthHost();
			CheckPeerLiveness();
			RetryDeferredCommands();
			FlushGhostRelay();
		}
		if (Net == null)
		{
			// CheckPeerLiveness синхронно завершил сессию (хост потерян):
			// дальнейший кадр обращается к Net — выходим
			return;
		}
		TickWorldSyncs();
		if (Net == null)
		{
			// TickWorldSyncs — длинная цепочка подсистем: синхронный разрыв сессии
			// внутри неё обращал бы следующие тики к мёртвому Net (NRE на Net.IsHost)
			return;
		}
		TickJoinHousekeeping();
		TickHostHeartbeat();
		float pumpStartedAt = Time.realtimeSinceStartup;
		int inboxMessagesProcessed = PumpInbox();
		LogHostHealth(pumpStartedAt, inboxMessagesProcessed);
	}

	// Живой прогон, мировая копия: хост ставит скорость мира, обе стороны пишут сердцебиение и
	// скриншоты в папку прогона. Гость закрывается по таймеру от момента готовности, хост —
	// от старта мира (обвязка даёт ему запас на вход гостя)
	private void TickLiveTest()
	{
		if (_liveTestWorldAt < 0f)
		{
			_liveTestWorldAt = Time.realtimeSinceStartup;
			LiveTest.NoteWorldStart();
			MpLog.Info($"LIVETEST: world role={LiveTest.Role} — started (life {LiveTest.Life})");
		}
		_liveTestFramesPerSecond += (1f / Mathf.Max(0.0001f, Time.unscaledDeltaTime) - _liveTestFramesPerSecond) * 0.05f;
		float elapsed = Time.realtimeSinceStartup - _liveTestWorldAt;
		if (LiveTest.Follow && elapsed - _liveTestFollowAt >= 1f)
		{
			_liveTestFollowAt = elapsed;
			FollowMovingVehicleForLiveTest();
		}
		if (LiveTest.IsHost && !_liveTestSpeedSet && SessionController.State == SessionState.Hosting)
		{
			_liveTestSpeedSet = true;
			VoxelTycoon.LazyManager<VoxelTycoon.TimeManager>.Current.TimeScale = LiveTest.Speed;
			MpLog.Info($"LIVETEST: world speed x{LiveTest.Speed}");
		}
		bool guest = !LiveTest.IsHost;
		if (guest && _liveTestGuestReadyAt < 0f && SessionController.State == SessionState.Ready)
		{
			_liveTestGuestReadyAt = elapsed;
			MpLog.Info("LIVETEST: guest ready — the measured part of the run starts");
			// Абсолютный дедлайн для копий сборки в меню: если гость после обрыва
			// вернётся в меню (хост не вернулся / join failed) и мирового тика больше
			// нет, копия меню должна закрыть процесс по таймеру, а не висеть до
			// дедлайна стенда (LIVETEST_PLAN, решение 11)
			SharedState.Set("VTMP.LiveTest.GuestDeadline", (double)Time.realtimeSinceStartup + LiveTest.DurationSeconds);
		}
		if (_liveTestScript == null && !string.IsNullOrEmpty(LiveTest.ScriptPath))
		{
			// Хост стартует сценарий сразу (он уже в мире), гость — только после готовности: до Ready
			// его мир ещё не загружен и действия нашли бы пустой мир. Сейв,
			// загруженный гостем посреди прогона, — одиночный мир: сценарий там идёт сразу. Игровые часы обеих сторон
			// идут от старта мира, поэтому тайминги строк сценария на сторонах совпадают.
			bool mayStart = LiveTest.IsHost || SessionController.State == SessionState.Ready || (LiveTest.Life > 1 && SessionController.State == SessionState.Solo);
			if (mayStart)
			{
				_liveTestScript = new LiveTestScript(LiveTest.ScriptPath);
				// строки хоста, пришедшие до загрузки мира гостя, разворачиваются в наблюдателя доставки
				foreach (var buffered in _liveTestPendingShareChunks)
				{
					_liveTestScript.OnSharedChunk(buffered.Text, buffered.History);
				}
				_liveTestPendingShareChunks.Clear();
			}
		}
		if (_liveTestScript != null)
		{
			_liveTestScript.Tick(elapsed);
		}
		if (elapsed - _liveTestBeatAt >= 10f)
		{
			_liveTestBeatAt = elapsed;
			// игра выставляет свой потолок кадров: потолок прогона возвращается при каждом сердцебиении
			Application.targetFrameRate = LiveTest.FrameRateCap;
			QualitySettings.vSyncCount = 0;
			MpLog.Info($"LIVETEST: role={LiveTest.Role} t={elapsed:0}s state={SessionController.State} fps={_liveTestFramesPerSecond:0}{LiveTestVehicleSummary()}{LiveTestCameraSummary()}{LiveTestPauseSummary()}");
			_liveTestScript?.Snapshot(elapsed, "beat");
			_liveTestScript?.LogBuildingCensus(elapsed);
		}
		if (LiveTest.ScreenshotSeconds > 0 && elapsed - _liveTestShotAt >= LiveTest.ScreenshotSeconds)
		{
			_liveTestShotAt = elapsed;
			// у второй жизни часы с нуля: без номера жизни её кадры затирали бы кадры первой
			string shotLife = LiveTest.Life > 1 ? $"-life{LiveTest.Life}" : "";
			ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(LiveTest.RunDirectory, "shots", $"{LiveTest.Role}{shotLife}-{(int)elapsed:D4}.png"));
		}
		// гость в окне переподключения таймером не закрывается: хост убит, и его возвращение гость
		// обязан встретить живым; после отказа окна (120 с) таймер догоняет сразу
		bool guestTimeIsUp = guest && !_reconnect.IsActive && _liveTestGuestReadyAt >= 0f && elapsed - _liveTestGuestReadyAt >= LiveTest.DurationSeconds;
		bool hostTimeIsUp = LiveTest.IsHost && elapsed >= LiveTest.DurationSeconds;
		if (guestTimeIsUp || hostTimeIsUp)
		{
			MpLog.Info($"LIVETEST: role={LiveTest.Role} time is up (t={elapsed:0}s) — quitting");
			Application.Quit();
		}
	}

	// Живой прогон: парк мира для сердцебиения — сколько машин всего, едут и стоят в депо.
	// Без этого «пустой» прогон неотличим от мира без машин и от мира, где они не загрузились
	private static string LiveTestVehicleSummary()
	{
		try
		{
			var vehicles = VoxelTycoon.LazyManager<VoxelTycoon.Tracks.VehicleManager>.Current.GetAll();
			int moving = 0;
			int inDepot = 0;
			for (int i = 0; i < vehicles.Count; i++)
			{
				if (vehicles[i].IsInDepot)
				{
					inDepot++;
				}
				else if (vehicles[i].Velocity > 0.01f)
				{
					moving++;
				}
			}
			return $" vehicles={vehicles.Count} moving={moving} inDepot={inDepot}";
		}
		catch (Exception ex)
		{
			MpLog.Error($"LIVETEST: vehicle count failed: {ex.Message}");
			return "";
		}
	}

	// Пауза мира в сердцебиении: хост придерживает мир, когда гость пропал, и отпускает после
	// его возврата — по этому полю вердикт судит, что пауза была снята, а не осталась навсегда
	private static string LiveTestPauseSummary()
	{
		// без try/catch: чтение одного свойства, а новый catch с одной лишь строкой журнала
		// растит долг гейта; до инициализации менеджера поля просто нет
		var timeManager = VoxelTycoon.LazyManager<VoxelTycoon.TimeManager>.IsInitialized
			? VoxelTycoon.LazyManager<VoxelTycoon.TimeManager>.Current : null;
		return timeManager != null ? $" paused={(timeManager.ForcedPause ? 1 : 0)}" : "";
	}

	// Живой прогон с follow=moving: камера держится за первой едущей машиной. Хост шлёт гостю
	// позиции только машин возле камеры гостя — машина вне кадра не передаётся вовсе, и прогон
	// пары без этого не проверяет ничего. Выбранную машину камера не отпускает, пока она есть:
	// остановка на станции и в развороте — не повод искать другую
	private void FollowMovingVehicleForLiveTest()
	{
		if (_liveTestFollowed != null)
		{
			if (FollowedVehicleMoving())
			{
				_liveTestFollowStalledSeconds = 0f;
				FollowAgainIfReleased();
				return;
			}
			// камера за вставшей машиной: зона стрима стоит, остальной мир уходит из рассылки
			// (экстраполяция, прыжок при возвращении в зону). Короткая остановка у переезда или
			// на пути — не повод менять объект: ждём LiveTestFollowStallSeconds, потом переключаемся
			_liveTestFollowStalledSeconds += 1f;
			if (_liveTestFollowStalledSeconds < LiveTestFollowStallSeconds)
			{
				return;
			}
			MpLog.Info($"LIVETEST: camera switches off stalled vehicle={_liveTestFollowed.Id}");
			_liveTestFollowed = null;
			_liveTestFollowStalledSeconds = 0f;
		}
		var vehicles = VoxelTycoon.LazyManager<VoxelTycoon.Tracks.VehicleManager>.Current.GetAll();
		for (int i = 0; i < vehicles.Count; i++)
		{
			var vehicle = vehicles[i];
			if (vehicle == null || vehicle.IsInDepot || vehicle.Velocity <= 0.01f || vehicle.Units.Count == 0)
			{
				continue;
			}
			// как кнопка «следовать» в окне машины: корень объекта машины стоит в начале
			// координат, едет трансформ первой секции
			_liveTestFollowed = vehicle;
			// ввод камеры выключен: без окна и фокуса игра каждый кадр видит нажатую кнопку
			// мыши и сбрасывает цель (GameCameraView.Move) — камера оставалась на месте
			VoxelTycoon.GameCameraView.Current.AllowInput = false;
			VoxelTycoon.GameCameraViewHelper.TryFollowVehicle(vehicle, LiveTestFollowDistance);
			MpLog.Info($"LIVETEST: camera follows vehicle={vehicle.Id}");
			return;
		}
	}

	private bool FollowedVehicleMoving()
	{
		return _liveTestFollowed != null && !_liveTestFollowed.IsInDepot
			&& _liveTestFollowed.Velocity > 0.01f && _liveTestFollowed.Units.Count > 0;
	}

	// игра сбрасывает цель камеры (смена вида, окно) — камера возвращается на машину
	private void FollowAgainIfReleased()
	{
		var view = VoxelTycoon.GameCameraView.Current;
		if (view == null || _liveTestFollowed.Units.Count == 0 || view.TargetTransform == _liveTestFollowed.Units[0].transform)
		{
			return;
		}
		VoxelTycoon.GameCameraViewHelper.TryFollowVehicle(_liveTestFollowed, LiveTestFollowDistance);
		_liveTestReFollows++;
	}

	// машина в кадре сердцебиения: по логу видно, догнала ли камера поезд (координаты секции
	// и цели камеры) и сколько раз цель пришлось вернуть
	private string LiveTestCameraSummary()
	{
		if (_liveTestFollowed == null || _liveTestFollowed.Units.Count == 0)
		{
			return " camera=-";
		}
		var unit = _liveTestFollowed.Units[0].transform.position;
		var view = VoxelTycoon.GameCameraView.Current;
		string target = view != null ? $"{view.Target.x:0},{view.Target.z:0}" : "?";
		return $" camera=vehicle:{_liveTestFollowed.Id}@{unit.x:0},{unit.z:0} target={target} refollows={_liveTestReFollows}";
	}

	// Работает и без сессии: карта, уборка временного сейва, кнопка тулбара, статусы передачи.
	private void TickOutsideSession()
	{
		FreezeWatchdog();
		SyncHostAutosaveSuppression();
		MultiplayerState.PumpMainThreadActions();
		// сообщение, ждавшее смены сцены (исход чекпоинта перед загрузкой другого мира или
		// новой игры), — тостом, как только в новом мире есть чем показать
		string pendingNotice = MultiplayerState.TakePendingNotice();
		if (pendingNotice != null)
		{
			NotifyStatic(pendingNotice);
		}
		// Контракты живут и без раздачи в мире раздельных предприятий, а оценивались только
		// в ветке хоста: в соло они не истекали и не теряли удовлетворённость, хотя поставки
		// засчитывались. Значки над складами и тосты «подписан/завершён» обновляются тем же
		// тиком, что и на хосте: в одиночной игре TickWorldSyncs не выполняется.
		if (SessionController.Role == SessionRole.Off && CompanyRegistry.IsSeparate)
		{
			TickSoloContracts();
			ContractBadges.Tick();
		}
		// карта: доступность ДО ранних выходов MP-Update — при выключенной
		// сессии контроллер сам сбрасывает мир/UI; sessionActive передаём явно
		MapOverlayController.Tick(Net != null && SessionController.Role != SessionRole.Off);
		if (!_tempNetSaveCleaned)
		{
			_tempNetSaveCleaned = true;
			CleanupTempNetSave();
		}
		if (!_toolbarButtonAdded)
		{
			TryAddToolbarButton();
		}
		// У мирового экземпляра SaveSync на клиенте pump остановлен (Stop при входе),
		// поэтому таймаут копии тикаем здесь, на главном потоке, каждый кадр.
		_saveSync?.TickCopyDelivery();
		_saveSync?.TickDoor();
		if (_saveSync != null)
		{
			while (_saveSync.StatusMessages.TryDequeue(out string queued))
			{
				Notify(queued);
			}
		}
	}

	// Одиночный/офлайн мир separate: контракты продолжают тикать, а тосты по изменению
	// снимка показываются без сети. Вынесено отдельным методом, чтобы этот путь можно было
	// проверить без Unity-цикла; ContractBadges.Tick (зависит от UnityEngine.Time) зовётся
	// рядом в TickOutsideSession.
	internal static void TickSoloContracts()
	{
		ContractRegistry.TickHost();
		ContractSync.NotifyChanges();
	}

	// Клиент: сторож связи с хостом. true = связь потеряна, мир заморожен, запущен реконнект —
	// остаток кадра пропускается.
	private bool ClientLinkLost()
	{
		float hostIdleSeconds = NetSession.PeerIdleSeconds(0);
		// IdleSeconds(нет записи в карте живости) == 0f — «>= 0f» принимало это за свежий
		// сигнал и обновляло метку каждый кадр: сторож 20с недостижим, пока записи нет
		// (случай закрывала только неявная связка NoteGone(0) -> RaiseLinkLost). Строгое
		// «> 0f» пропускает лишь отсутствие записи: без неё метка стареет и сторож звучит
		// сам. Для живой записи 0f возможна разве что кадр-другой (квант float у секунд
		// с момента старта процесса), дальше разность > 0 — порогу 20с это не мешает.
		if (hostIdleSeconds is > 0f and < 20f)
		{
			_lastHostRxAt = Time.unscaledTime;
		}
		if (_lastHostRxAt > 0f
			&& !_reconnect.IsActive
			&& (SessionController.State == SessionState.Ready
				|| SessionController.State == SessionState.ReceivingCheckpoint
				|| SessionController.State == SessionState.LoadingWorld)
			&& Time.unscaledTime - _lastHostRxAt > 20f)
		{
			MpLog.Info("LINK-WATCHDOG: 20с без сообщений хоста — считаем связь потерянной");
			Net.FlagHostDisconnected();
		}
		if (!Net.ConsumeHostDisconnected())
		{
			return false;
		}
		PauseWorldForLostHost();
		MultiplayerState.ClientFrozen = true;
		NotifyStatic(MpStrings.Get("mp_frozen_blocked"));
		_reconnect.OnLinkLost(_sessionClosedByHost, HandleHostDisconnected);
		return true;
	}

	// Тики, общие для обеих ролей, плюс хостовые рассылки состояния.
	private void TickSessionSyncs()
	{
		if (Net.IsHost)
		{
			CheckDisconnectEpisode();
			SteamAuth.Tick();
			StatsSync.TickHost();
			WorldStateSync.TickHost();
			CityGrowthSync.Tick();
			RouteSync.TickRouteDebounce();
			MoneySync.FlushMoneySync();
		}
		// Насос заглушек перестройщика (запасной путь TrackRebuildSync) нужен ОБЕИМ ролям: хост
		// рассылает замены всем, клиент шлёт хосту. Host-only точка насоса оставляла клиентский
		// буфер неотправленным навсегда (при отказе основного патча — рассинхрон заглушек).
		TrackRebuildSync.FlushEventPending();
		SteamSnsTransport.Tick();
		_cursorSync.Update(Net);
		DrainCursorPackets();
		TickMultiplayerUi();
		_citySync.Update(Net);
		RouteEditSync.Update(Net);
		TickLogShare();
	}

	// Общий лог: строки Info/Error обеих сторон складываются в один файл shared-*.log у каждого игрока
	// (свои строки — с пометкой роли, чужие приходят сообщением LogShare). Объём мал: без VERBOSE.
	private void TickLogShare()
	{
		try
		{
			// LiveTest нуждается в постоянных LogShare-чанках даже при opt-in=false;
			// это только рантайм-флаг, MpSettings.Save() его не меняет.
			bool enabled = (MpSettings.Data.ShareLogs || LiveTest.Active) && Net != null && Net.IsActive;
			MpLog.ShareEnabled = enabled;
			if (!enabled || !Net.HasAudience() || Time.unscaledTime < LogShare.Current.NextAt)
			{
				return;
			}
			LogShare.Current.NextAt = Time.unscaledTime + 1.5f;
			string chunk = MpLog.TakeShareLines(300, 40000);
			if (string.IsNullOrEmpty(chunk))
			{
				return;
			}
			string label = Net.IsHost ? "host" : "guest";
			chunk = MpLog.RedactSharedText(chunk);
			MpLog.AppendShared(label + " (me)", chunk);
			string json = MpJson.Serialize(new NetMessage
			{
				Type = MsgType.LogShare,
				LogText = chunk,
				LogFrom = label
			});
			if (Net.IsHost)
			{
				Net.BroadcastLow(json);
			}
			else
			{
				Net.SendToHost(json);
			}
		}
		catch (Exception ex)
		{
			MpLog.Swallowed("ModEntry.TickLogShare", ex);
		}
	}

	// Клиент: поток позиций/груза (не больше 64 пакетов за кадр) и очереди отложенного применения.
	private void TickClientStreams()
	{
		try
		{
			int positionMessagesProcessed = 0;
			while (positionMessagesProcessed < 64 && NetSession.PositionInbox.TryDequeue(out string positionJson))
			{
				positionMessagesProcessed++;
				_vehicleSync.Positions.HandlePositionJson(positionJson);
			}
			byte[] positionBytes;
			while (positionMessagesProcessed < 64 && NetSession.PositionBinInbox.TryDequeue(out positionBytes))
			{
				positionMessagesProcessed++;
				_vehicleSync.Positions.HandlePositionBinary(positionBytes);
			}
			while (positionMessagesProcessed < 64 && NetSession.CargoBinInbox.TryDequeue(out positionBytes))
			{
				positionMessagesProcessed++;
				HandleCargoBinary(positionBytes);
			}
			_vehicleSync.Positions.UpdateClient(VehicleSync.FindVehiclePublic);
		}
		catch (Exception ex)
		{
			MpLog.Error($"PositionStream client update failed: {ex.Message}");
		}
		CheckPeerLiveness();
		LogPosHealthClient();
		LogDeferredHealth();
		BuildingResyncRequests.Flush();
		PendingCommands.Scan();
		MigrateDependencyWakeupsFlagIfNeeded();
		ProcessDependencyReadyQueue();
		RetryDeferredConfirmations();
		DependencyBackgroundSweep();
		DependencyRecoveryTick();
	}

	private void TickWorldSyncs()
	{
		_buildPreview.Tick();
		_terrainSync.Update(Net);
		if (Net.IsHost)
		{
			MoneySync.TickCompanyHooks();
			MoneySync.FlushMoneySync();
			CompanyResearchSync.FlushIfDirty();
			AuthorshipSync.FlushIfDirty();
			ContractRegistry.TickHost();
			ContractSync.FlushIfDirty();
			ModStateSync.TickHost();
			ModFieldSync.TickHost();
			WorldSyncHost.Tick();
			_vehicleSync.UpdateHost(Net);
			_productionSync.UpdateHost(Net);
			_conveyorSync.FlushHost(Net);
			_conveyorSync.UpdateCensus(Net);
		}
		RemovalFlow.ClientTick();
		ContractBadges.Tick();
		WorldSyncClient.Tick();
		ProductionSync.ApplyDeferredStorageEntries();
		WorldSyncClient.TickFleetChunkStall();
		if (Net.IsHost && Net.HasAudience())
		{
			ContinueReplayFlush();
		}
		if (Net != null && Net.IsActive && !Net.IsHost)
		{
			_conveyorSync.UpdateParkedSpawns();
			// бинарные чанки разбирает pump, пока он владеет передачей (джойн):
			// параллельный дрейн двумя потоками гонял _expectedChunkIndex
			if (_saveSync == null || !_saveSync.PumpOwnsInbox)
			{
				_saveSync?.DrainBinaryChunks();
			}
		}
	}

	// Хвосты входа игроков: снятие паузы, когда аудитории не осталось; отключение пиров,
	// переполнивших буфер повтора; истёкшие окна восстановления.
	private void TickJoinHousekeeping()
	{
		if (_pausedForJoin && Net.IsHost && !Net.HasAudience())
		{
			// Стираем только хвосты сорвавшегося входа. Recovering-запись — окно
			// реконнекта ДРУГОГО игрока (KeepForRecovery, 120 с): она не должна
			// кончаться из-за того, что входивший в этот момент пир сорвался.
			// Стертая здесь без парной чистки PlayerRegistry, она оставляла
			// игрока-призрака «восстанавливается» до конца сессии — SweepExpiredRecovery
			// чистит ростер только по записям, которые ещё в реестре.
			foreach (int peerKey in HostPeerRegistry.AllPeerKeys())
			{
				if (HostPeerRegistry.Find(peerKey)?.RecoveringUntil > 0)
				{
					continue;
				}
				HostPeerRegistry.Remove(peerKey);
			}
			MultiplayerState.JoinReplay = false;
			ResumeIfPausedForJoin();
		}
		var overflowedPeers = HostPeerRegistry.OverflowedPeers();
		for (int i = 0; i < overflowedPeers.Count; i++)
		{
			MpLog.Error($"REPLAY-OVERFLOW: disconnecting peer {overflowedPeers[i]} for fresh baseline");
			NetSession.DisconnectPeer(overflowedPeers[i], "replay overflow");
			CloseJoinAttempt(overflowedPeers[i], success: false);
		}
		HostPeerRegistry.SweepExpiredRecovery();
		// StreamInbox на хосте не имеет потребителя (см. DrainStreamInboxOnHost) —
		// дренируем, чтобы клиент не копил кадры до OOM
		int droppedStreamFrames = Net != null && Net.IsHost ? Net.DrainStreamInboxOnHost() : 0;
		if (droppedStreamFrames > 0)
		{
			MpLog.Error($"RX-STREAM-DISCARDED: хост отбросил {droppedStreamFrames} кадр(ов) kind=2 — на хосте их читать некому");
		}
	}

	// Хост, раз в 3 с: время, надгробия маршрутов, состояние сигналов; реже — версии объектов
	// (каждый 7-й такт) и сверка парка/зданий (каждый 5-й).
	private void TickHostHeartbeat()
	{
		if (Net.IsHost && Time.unscaledTime - _lastTimeSyncHeartbeat > 3f)
		{
			_lastTimeSyncHeartbeat = Time.unscaledTime;
			SendRouteTombstones();
			BroadcastTimeSyncIfHost();
			_versionSyncCounter++;
			if (_versionSyncCounter >= 7)
			{
				_versionSyncCounter = 0;
				TickTimed("VersionSync", () =>
				{
					CommandPipeline.SendVersionSync(Net, 0, null);
				});
			}
			TickTimed("SignalStateSync", () =>
			{
				SignalSync.TickStateSync(Net);
			});
		}
	}

	// Разбор входящих сообщений, не больше 100 за кадр. Возвращает число разобранных.
	private int PumpInbox()
	{
		string json = null;
		int inboxMessagesProcessed = 0;
		// голова парковки pump дочитывается РАНЬШЕ Inbox (придержанные при
		// входе сообщения старее всего свежего) — но тем же конвейером, что и Inbox
		// во время джойна Inbox+бинарные чанки разбирает ТОЛЬКО pump-поток SaveSync:
		// флаг перечитается на каждой итерации, чтобы смена владельца была видна сразу
		while (inboxMessagesProcessed < 100
			&& Net != null
			&& (_saveSync == null || !_saveSync.PumpOwnsInbox)
			&& (NetSession.TryDequeueParkedHead(out json) || NetSession.TryDequeueInbox(out json)))
		{
			inboxMessagesProcessed++;
			if (!ProcessInboxMessage(json))
			{
				break;
			}
		}
		return inboxMessagesProcessed;
	}

	// Одно сообщение: фильтры -> (хост) ворота и открытие операции -> Handle -> закрытие
	// операции / учёт подтверждения. false = Handle() синхронно завершил сессию
	// (SessionClosing/HandleHostDisconnected), разбор очереди надо прекратить.
	private bool ProcessInboxMessage(string json)
	{
		if (!TryDecodeInboxMessage(ref json, out var message, out int peerKey))
		{
			return true;
		}
		bool isHostCommand = Net.IsHost && OperationStreams.IsCommand(message.Type);
		if (isHostCommand && !HostCommandAdmitted(message, peerKey, json))
		{
			return true;
		}
		if (HostDropsUnadmitted(message, isHostCommand, peerKey))
		{
			return true;
		}
		bool isWorldConfirmation = !Net.IsHost && message.OpSeq != 0 && IsWorldConfirmation(message);
		if (isHostCommand)
		{
			if (!BeginHostOperation(message, peerKey, json))
			{
				return true;
			}
		}
		else if (isWorldConfirmation)
		{
			MpOpContext.BeginApply();
		}
		bool handleSucceeded = true;
		try
		{
			Handle(message, peerKey);
		}
		catch (Exception handleError)
		{
			MpLog.Error($"Handle({message.Type}) failed: {handleError}");
			handleSucceeded = false;
		}
		if (Net == null)
		{
			// пост-обработка операции обращается к Net — выходим без неё
			return false;
		}
		if (!Net.IsHost && handleSucceeded
			&& (message.Type == MsgType.TrackBuildConfirmed
				|| message.Type == MsgType.BuildConfirmed
				|| message.Type == MsgType.VehicleLifecycle))
		{
			PokeDeferredConfirmations();
			if (message.Type == MsgType.TrackBuildConfirmed)
			{
				try
				{
					_conveyorSync.WakeParkedSpawns();
				}
				catch (Exception wakeError)
				{
					MpLog.Dbg($"ModEntry.ProcessInboxMessage: _conveyorSync.WakeParkedSpawns failed: {wakeError.Message}");
				}
			}
		}
		if (isHostCommand)
		{
			CompleteHostOperation(message, peerKey, json, handleSucceeded);
		}
		// только для подтверждений мира: ApplyDeferred переживает только сообщение-подтверждение
		// (BeginApply сбрасывает флаг только у таких типов). Без этой проверки
		// протухший флаг загонял в deferred-очередь ЛЮБЫЕ клиентские сообщения
		// (TimeSync, курсоры, TrackBuildConfirmed хоста) — они применялись
		// повторно и забивали cap-64
		if (isWorldConfirmation)
		{
			// и при исключении в хендлере подтверждение могло примениться наполовину:
			// передаём фактический результат — handledOk=false уводит клиент в
			// BreakClientApply (как симметричный сбой на хосте уходит в Rollback/MpTaint);
			// тихий пропуск не снимал pending-команду и не двигал ClientWorldSeq
			FinishClientConfirmation(message, json, handleSucceeded);
		}
		return true;
	}

	// Разбор и фильтры входящего кадра. false = кадр отброшен: чужое поколение сессии,
	// битый JSON, неизвестный тип, устаревший снимок или кадр мира, уже лежащий в сейве.
	// json на выходе — без служебного префикса поколения/пира.
	private bool TryDecodeInboxMessage(ref string json, out NetMessage netMessage, out int peerKey)
	{
		netMessage = null;
		int messageGeneration = NetSession.ParseGenerationAndPeerTag(ref json, out peerKey);
		if (messageGeneration >= 0 && messageGeneration != NetSession.CurrentGeneration)
		{
			return false;
		}
		if (json == null || json.Length > NetSession.InboundJsonMaxBytes)
		{
			return false;
		}
		try
		{
			netMessage = MpJson.Deserialize<NetMessage>(json);
		}
		catch (Exception swallowed)
		{
			MpLog.WorldFault("ModEntry.TryDecodeInboxMessage: MpJson.Deserialize", swallowed);
			return false;
		}
		if (!Net.IsHost)
		{
			_lastHostRxAt = Time.unscaledTime;
		}
		if (netMessage == null || !Enum.IsDefined(typeof(MsgType), netMessage.Type))
		{
			MpLog.Error("RX: null/invalid message, skipping");
			return false;
		}
		if (!Net.IsHost && netMessage.CaptureSeq != 0)
		{
			if (StaleGuard.IsStale(netMessage.Type, netMessage.WorldInstanceId, netMessage.CaptureSeq))
			{
				MpLog.Dbg($"STALE: {netMessage.Type} seq={netMessage.CaptureSeq} — отброшен");
				return false;
			}
			StaleGuard.Accept(netMessage.Type, netMessage.WorldInstanceId, netMessage.CaptureSeq);
		}
		// полоса World — метрика порядка + граница сейва.
		// WLSeq строгая монотонность = детектор регрессий (ORDER-GAP).
		// WorldSeq <= S (сейва, из которого загрузились) = кадр уже в сейве
		if (!Net.IsHost && MessageClassification.IsWorldLane(netMessage.Type))
		{
			NetSession.NoteWorldFrameClient(netMessage.WLSeq ?? 0);
			if (NetSession.SkipWorldSeqUpTo > 0
				&& netMessage.WorldSeq != 0
				&& netMessage.WorldSeq <= NetSession.SkipWorldSeqUpTo
				&& !IsServiceWorldType(netMessage.Type))
			{
				NetSession.NoteBoundarySkip();
				return false;
			}
		}
		return true;
	}

	// Хост разбирает только сообщения соединения, прошедшего Hello (допуск ставится в
	// OnClientJoined): подключившееся без Hello получало полные снимки производства,
	// статистики, конвейеров, контрактов и авторства по своим запросам. Поток входа
	// (Hello, запрос сейва, отказ от приёма) идёт как прежде, команды — через ворота
	// HostCommandAdmitted. isHostCommand уже включает «мы хост»
	private static bool HostDropsUnadmitted(NetMessage netMessage, bool isHostCommand, int peerKey)
	{
		if (!Net.IsHost || isHostCommand || MessageClassification.IsPumpFlow(netMessage.Type)
			|| NetSession.AcceptsSessionState(peerKey))
		{
			return false;
		}
		// OnJoinPeerDisconnected снимает допуск и может начать эпизод ожидания раньше,
		// чем PumpInbox разберёт уже пришедший PlayerLeaving. Это уведомление об уходе,
		// а не состояние мира: даём ему дойти, чтобы снять ложную паузу 120 с.
		if (netMessage.Type == MsgType.PlayerLeaving && HostPeerRegistry.Find(peerKey)?.RecoveringUntil > 0)
		{
			MpLog.Info($"PLAYER-LEAVING: admitted after disconnect episode start (peer {peerKey})");
			return false;
		}
		NoteUnadmitted(netMessage.Type, peerKey);
		return true;
	}

	// Общие ворота входящей команды и deferred-повтора: payload-капы
	// BuildIntent/ReferencePayloadOverCap и чужой WorldInstanceId. Ни один из
	// этих случаев не должен доходить до Handle.
	internal static HostCommandGateVerdict CheckHostCommandGate(NetMessage netMessage)
	{
		if (CommandPayloadLimits.BuildIntentPayloadOverCap(netMessage) || CommandPayloadLimits.ReferencePayloadOverCap(netMessage)
			|| CommandPayloadLimits.CommandPayloadOverCap(netMessage))
		{
			return HostCommandGateVerdict.PayloadOverCap;
		}
		if (!string.IsNullOrEmpty(netMessage.WorldInstanceId)
			&& Net != null && Net.IsHost
			&& netMessage.WorldInstanceId != MultiplayerState.WorldInstanceId)
		{
			return HostCommandGateVerdict.ForeignWorld;
		}
		return HostCommandGateVerdict.Allowed;
	}

	// Хост: можно ли сейчас вообще принимать команду. false = команда отклонена
	// (идёт восстановление мира / вход не завершён) либо придержана до готовности пира.
	// VT205-06: nonce команды обязан совпадать с nonce потока, зарегистрированного
	// за пиром в HostPeerRegistry/OperationStreams. Чужой nonce раньше не отвергался
	// (Resolve падал в поток отправителя), и его echo подтверждало чужие pending-операции.
	internal static bool HasCanonicalPeerNonce(NetMessage netMessage, int peerKey, out string canonicalNonce)
	{
		canonicalNonce = null;
		if (netMessage == null || peerKey == 0)
		{
			return false;
		}
		var peer = HostPeerRegistry.Find(peerKey);
		string peerNonce = peer?.JoinNonce;
		if (string.IsNullOrEmpty(peerNonce)
			|| !string.Equals(peerNonce, netMessage.JoinNonce, StringComparison.Ordinal)
			|| !OperationStreams.IsNonceOfPeer(peerKey, peerNonce))
		{
			return false;
		}
		canonicalNonce = peerNonce;
		return true;
	}

	private static bool HostCommandAdmitted(NetMessage netMessage, int peerKey, string json)
	{
		// Нулевой ключ транспорт на хосте не выдаёт (AllocPeerKey >= 1): peerKey=0 бывает
		// только у кадра с неразобранным тегом gen|peer| (ParseGenerationAndPeerTag -> -1).
		// Раньше такой кадр допускался как команда «самого хоста» (атрибуция MainRecord).
		// Отказ без ack: адресат неизвестен, а SendAck по нулю ушёл бы бродкастом
		// чужим клиентам. Fail-closed — как ActorCompany/SendFile для неидентифицированного пира.
		if (peerKey == 0)
		{
			MpLog.Error($"OPSTREAM: command {netMessage.Type} seq={netMessage.OpSeq} from unidentified peer (unparsed gen|peer| tag) — rejected");
			return false;
		}
		if (MpTaint.CommandsBlocked)
		{
			MpLog.Info($"OPSTREAM: command {netMessage.Type} rejected — world recovery in progress");
			CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq);
			return false;
		}
		// Команда с массивами за потолком — crafted-вход: отказ ДО фазы пира и
		// буферизации гейта входа (придержанная команда применилась бы позже тем же
		// линейным проходом по всем зданиям). Клиент откатывает свой оптимизм по ack.
		// BuildIntent — препятствия, рельеф и рельсы; разворот конвейеров и провода —
		// ссылки, по каждой из которых команда ходила по всем зданиям мира
		HostCommandGateVerdict gate = CheckHostCommandGate(netMessage);
		if (gate == HostCommandGateVerdict.PayloadOverCap)
		{
			MpLog.Info(
				$"PAYLOAD-DENIED: {netMessage.Type} seq={netMessage.OpSeq} from peer {peerKey} — client arrays over cap, rejecting");
			CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq);
			return false;
		}
		if (gate == HostCommandGateVerdict.ForeignWorld)
		{
			MpLog.Error($"OPSTREAM: command from foreign world {netMessage.WorldInstanceId}, rejecting");
			CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq);
			return false;
		}
		var peer = HostPeerRegistry.Find(peerKey);
		if (!HostPeerCommandIdentityAllowed(netMessage, peer, peerKey))
		{
			return false;
		}
		bool peerReady = peer != null && peer.Phase == HostPeerPhase.Ready;
		if (SessionController.CanSubmitCommands && peerReady)
		{
			return true;
		}
		if (SessionController.CanSubmitCommands && peer != null && peer.Phase == HostPeerPhase.WaitingReady)
		{
			if (BufferJoinGateCommand(peerKey, json))
			{
				MpLog.Info(
					$"JOIN-GATE: command {netMessage.Type} seq={netMessage.OpSeq} from peer {peerKey} "
						+ "buffered (peer phase=WaitingReady) — применится по готовности");
			}
			else
			{
				CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq);
			}
		}
		else
		{
			MpLog.Info(
				$"JOIN-GATE: command {netMessage.Type} seq={netMessage.OpSeq} from peer {peerKey} rejected — join not finished "
					+ $"(session={SessionController.State}, peer phase={peer?.Phase.ToString() ?? "unknown"})");
			CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq);
		}
		return false;
	}

	private static bool HostPeerCommandIdentityAllowed(NetMessage netMessage, HostPeerState peer, int peerKey)
	{
		if (peer != null)
		{
			if (!HostCommandActorFieldsMatch(netMessage, peer))
			{
				MpLog.Info($"ACTOR-DENIED: {netMessage.Type} seq={netMessage.OpSeq} from peer {peerKey} claims a foreign actor/company field");
				CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq, "no_company_assignment");
				return false;
			}
			if (string.IsNullOrEmpty(peer.JoinNonce)
				|| !string.Equals(netMessage.JoinNonce, peer.JoinNonce, StringComparison.Ordinal))
			{
				MpLog.Info($"OPSTREAM: command {netMessage.Type} seq={netMessage.OpSeq} from peer {peerKey} rejected — nonce is not the peer's canonical nonce");
				CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq, "apply_error");
				return false;
			}
		}
		if (!HasCanonicalPeerNonce(netMessage, peerKey, out _))
		{
			MpLog.Info($"OPSTREAM: command {netMessage.Type} seq={netMessage.OpSeq} from peer {peerKey} rejected — nonce is not bound to this peer");
			CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq);
			return false;
		}
		return true;
	}

	// Живая команда: клиентские actor/company-поля обязаны совпадать с компанией,
	// назначенной хосту этому пиру. Сами обработчики всё равно берут актора из
	// HostPeerRegistry; отказ здесь — явный fail-closed вместо тихого игнора подделки.
	private static bool HostCommandActorFieldsMatch(NetMessage msg, HostPeerState peer)
	{
		if (msg == null || peer == null || string.IsNullOrEmpty(peer.CompanyGuid))
		{
			return true;
		}
		var actor = CompanyRegistry.ByGuid(peer.CompanyGuid);
		if (actor == null)
		{
			return true;
		}
		if (msg.CompanyId != 0 && msg.CompanyId != actor.CompanyId)
		{
			return false;
		}
		if (msg.HqCompanyId != 0 && msg.HqCompanyId != actor.CompanyId)
		{
			return false;
		}
		if (msg.Type == MsgType.VehiclePurchaseIntent && msg.Vehicle != null
			&& msg.Vehicle.CompanyId != 0 && msg.Vehicle.CompanyId != actor.CompanyId)
		{
			return false;
		}
		if (!string.IsNullOrEmpty(msg.ContractActorGuid)
			&& !string.Equals(msg.ContractActorGuid, actor.Guid, StringComparison.Ordinal))
		{
			return false;
		}
		if (!string.IsNullOrEmpty(msg.CompanyGuid)
			&& !string.Equals(msg.CompanyGuid, actor.Guid, StringComparison.Ordinal))
		{
			return false;
		}
		return true;
	}

	// Хост: открыть операцию для команды — дубликаты (OperationStreams),
	// сверка версий объектов, затем контекст операции + буфер исходящих + журнал мутаций.
	// false = команда не исполняется (ack уже отправлен, где он нужен).
	private static bool BeginHostOperation(NetMessage netMessage, int peerKey, string json)
	{
		// VT205-17: клиентский WorldSeq не доверенный — обнуляем до любых чтений/эха
		// (sendToHostRaw/старый клиент мог прислать long.MaxValue). Настоящий номер
		// назначается OperationStreams.Complete и рестампится EndOpBuffer при публикации.
		MpOpContext.ClearClientWorldSeq(netMessage);
		// Номер операции обязан помещаться в младшие 40 бит: идентификатор денежной записи
		// собирается как «игрок << 40 | номер», и номер со старшими битами накладывался на
		// уже проведённую запись — платёж считался сделанным, а покупка уходила бесплатно
		if ((netMessage.OpSeq >> 40) != 0)
		{
			MpLog.Error($"OPSTREAM: command {netMessage.Type} seq={netMessage.OpSeq} out of range, rejecting");
			CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq);
			return false;
		}
		// VT205-06: перед Begin ещё раз сверяем nonce с каноническим (между воротами и
		// Begin мог пройти re-Hello того же пира), а ActorPlayerId штампуем серверным
		// значением потока: echo/подтверждения несут актёра-отправителя, а не заявку клиента.
		if (!HasCanonicalPeerNonce(netMessage, peerKey, out string canonicalNonce))
		{
			MpLog.Info($"OPSTREAM: command {netMessage.Type} seq={netMessage.OpSeq} from peer {peerKey} lost its canonical nonce before Begin — rejected");
			CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, OperationStreams.WorldSeq);
			return false;
		}
		netMessage.JoinNonce = canonicalNonce;
		netMessage.ActorPlayerId = OperationStreams.PlayerIdOf(peerKey);
		var verdict = OperationStreams.Begin(peerKey, canonicalNonce,
			netMessage.OpSeq, OperationStreams.HashOf(json), out long opWorldSeq);
		if (verdict == OperationStreams.Verdict.DuplicatePending)
		{
			MpLog.Info($"OPSTREAM gate: {netMessage.Type} seq={netMessage.OpSeq} concurrent duplicate (no ack)");
			return false;
		}
		if (verdict != OperationStreams.Verdict.Proceed)
		{
			MpLog.Info($"OPSTREAM gate: {netMessage.Type} seq={netMessage.OpSeq} -> {verdict} (skipped)");
			long worldSeq = (verdict == OperationStreams.Verdict.DuplicateApplied && opWorldSeq != 0)
				? opWorldSeq
				: OperationStreams.WorldSeq;
			string reasonId = verdict == OperationStreams.Verdict.DuplicateRejected
				? RejectReasonCodes.IdOf(OperationStreams.ReasonOf(peerKey, canonicalNonce, netMessage.OpSeq))
				: null;
			int ackCode = CommandPipeline.AckCodeOf(verdict);
			if (ackCode >= 0)
			{
				CommandPipeline.SendAck(Net, peerKey, netMessage, ackCode, worldSeq, reasonId);
			}
			return false;
		}
		var plannedTouched = ObjectVersions.PlannedTouchedOf(netMessage);
		string mismatchedKey = CommandPipeline.FindVersionMismatch(plannedTouched, netMessage);
		if (mismatchedKey != null)
		{
			MpLog.Info(
				$"OPSTREAM needs-refresh: {netMessage.Type} seq={netMessage.OpSeq} key={mismatchedKey} "
					+ $"expected={CommandPipeline.ClientVersionOf(netMessage, mismatchedKey)} actual={ObjectVersions.Get(mismatchedKey)}");
			OperationStreams.ForgetOp(peerKey, canonicalNonce, netMessage.OpSeq);
			CommandPipeline.SendVersionSync(Net, peerKey, plannedTouched);
			CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.NeedsRefresh, OperationStreams.WorldSeq);
			return false;
		}
		MpOpContext.BeginOp(netMessage.OpSeq, peerKey, netMessage.ActorPlayerId, canonicalNonce, opWorldSeq);
		MpOpContext.SetPlannedTouched(plannedTouched);
		NetSession.BeginOpBuffer();
		MutationJournal.Open();
		return true;
	}

	// Хост: закрыть операцию после Handle — отложить, применить (журнал + выпуск буфера
	// исходящих) или отклонить (буфер выбросить, при сбое откатить мир) и отправить ack.
	// Сама пост-обработка под защитой: исключение в Complete/EndOpBuffer/Append раньше
	// оставляло журнал мутаций открытым и обходило И Rollback, И MpTaint — мутированный
	// мир без отката и пометки. Теперь в catch достраивается та же лестница «откат,
	// иначе тайнт» и отправляется терминальный ack Rejected, а Close гарантирован finally.
	private static void CompleteHostOperation(NetMessage netMessage, int peerKey, string json, bool handleSucceeded)
	{
		// true = судьба операции уже решена общим путём (отложена/опубликована/откатана/
		// помечена тайнтом либо отклонена без отката) — аварийной сетке пересматривать её
		// нельзя: повторный Rollback удвоил бы возвраты денег и постройки
		bool outcomeSettled = false;
		try
		{
			var applyResult = MpOpContext.ResolveResult(handleSucceeded);
			bool operationApplied = applyResult == ApplyResult.Applied;
			bool operationFailed = applyResult == ApplyResult.Failed;
			if (applyResult == ApplyResult.Applied)
			{
				MpLog.Info($"OP op={netMessage.OpSeq} {netMessage.Type} APPLIED");
				// VT205-24: команды без собственных NoteTouched (TrackBuildConfirmed,
				// DemolishConfirmed, TNTIntent, VehiclePurchaseIntent) всё равно
				// бампят заявленные ключи — иначе ExpectedKeys/needs-refresh для них
				// были вакуумны. Свои NoteTouched остаются точнее и идут в тот же набор.
				MpOpContext.NotePlannedTouchedAsActual();
				ObjectVersions.BumpAll(MpOpContext.ActualTouched, netMessage.JoinNonce);
			}
			if (applyResult == ApplyResult.Deferred)
			{
				NetSession.EndOpBuffer(flush: false, 0);
				MpOpContext.EndOp();
				OperationStreams.Defer(peerKey, netMessage.JoinNonce, netMessage.OpSeq);
				if (!EnqueueDeferredCommand(json, netMessage, peerKey))
				{
					OperationStreams.Complete(peerKey, netMessage.JoinNonce, netMessage.OpSeq, applied: false, out var rejectedWorldSeq,
						RejectReasonCodes.CodeOf(MpOpContext.RejectReason ?? MpOpContext.PartialReason));
					CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected, rejectedWorldSeq,
						MpOpContext.RejectReason ?? MpOpContext.PartialReason);
				}
				// команда не применена — заглушки, возникшие при её попытке, откатываются вместе с ней
				VoxelTycoonMP.Patches.TrackBuildSync.DiscardDeferredRebuildJournals();
				outcomeSettled = true;
				return;
			}
			if (MpOpContext.RejectedThisOp && !operationFailed)
			{
				MpLog.Info($"OPSTREAM op seq={netMessage.OpSeq} ({netMessage.Type}) REJECTED by handler: {MpOpContext.RejectReason}");
			}
			else if (MpOpContext.PartialApply)
			{
				MpLog.Info(
					$"OPSTREAM op seq={netMessage.OpSeq} ({netMessage.Type}) PARTIAL apply "
						+ $"(state published, seq kept): {MpOpContext.PartialReason}");
			}
			else if (!handleSucceeded)
			{
				MpLog.Info($"OPSTREAM op seq={netMessage.OpSeq} ({netMessage.Type}) handler exception (state published, seq kept)");
			}
			string operationReason = operationApplied ? null : (MpOpContext.PartialReason ?? MpOpContext.RejectReason);
			int operationReasonCode = RejectReasonCodes.CodeOf(operationReason);
			// Снимок доверенного актора ДО EndOp: в журнал не должен попасть
			// клиентский JSON как источник актора/плательщика.
			var journalActor = MpOpContext.CaptureJournalActor();
			MpOpContext.EndOp();
			OperationStreams.Complete(peerKey, netMessage.JoinNonce, netMessage.OpSeq,
				operationApplied, out var appliedWorldSeq, operationReasonCode);
			if (operationApplied)
			{
				json = OpJournal.TextOf(netMessage, json);
				OpJournal.Append(appliedWorldSeq, json, journalActor);
				// заглушки-замены, отложенные применением этой команды, — в журнал СТРОКОЙ после
				// записи самой команды: иначе краш-реплей применял бы их до сноса на занятых клетках
				VoxelTycoonMP.Patches.TrackBuildSync.FlushDeferredRebuildJournals();
				NetSession.EndOpBuffer(flush: true, appliedWorldSeq);
				// буфер выпущен — операция опубликована, откат больше невозможен
				outcomeSettled = true;
			}
			else
			{
				// отклонённая (не Failed) операция общим путём не откатывается — сетке тоже нельзя
				outcomeSettled = !operationFailed;
				NetSession.EndOpBuffer(flush: false, 0);
				// отказ/откат: заглушки этой команды в журнал не идут
				VoxelTycoonMP.Patches.TrackBuildSync.DiscardDeferredRebuildJournals();
				if (operationFailed)
				{
					// помечаем исход ДО лестницы: сама она не бросает (Rollback глотает
					// внутренние сбои, MpTaint ставит Active до рискованных вызовов), а сбой
					// лога/уведомления после не должен заставлять сетку откатывать повторно
					outcomeSettled = true;
					if (MutationJournal.Rollback())
					{
						MpLog.Info($"OPSTREAM op seq={netMessage.OpSeq} rolled back — honest failure, nothing published");
						NotifyStatic(MpStrings.Get("mp_action_failed_rolled_back"));
					}
					else
					{
						MpTaint.Begin(
							$"операция {netMessage.Type} seq={netMessage.OpSeq} изменила мир и упала, откат не удался: "
								+ $"{MpOpContext.PartialReason ?? MpOpContext.RejectReason ?? "исключение"}");
					}
				}
			}
			CommandPipeline.SendAck(Net, peerKey, netMessage,
				operationApplied ? NetSession.OpResultCodes.Ok : NetSession.OpResultCodes.Rejected, appliedWorldSeq, operationReason);
		}
		catch (Exception postError)
		{
			try
			{
				// терминальная уборка независимо от места сбоя; идемпотентна — EndOpBuffer(false)
				// над уже разобранным буфером и повторный EndOp ничего не делают (EndOp дважды
				// зовётся и обычным путём отложенных повторов, см. ExecuteGatedRetry).
				// Своя защита: бросившая один раз EndOpBuffer не должна сорвать и лестницу ниже
				NetSession.EndOpBuffer(flush: false, 0);
				MpOpContext.EndOp();
			}
			catch (Exception cleanupError)
			{
				MpLog.Error($"OPSTREAM op seq={netMessage.OpSeq} post-processing cleanup failed: {cleanupError.Message}");
			}
			MpLog.Error($"OPSTREAM op seq={netMessage.OpSeq} ({netMessage.Type}) post-processing failed: {postError}");
			// записи-замены этой операции не должны переживать аварийную пост-обработку: при
			// откате мира (не settled) они откатились вместе с ним, а выброс между
			// outcomeSettled и Discard общего пути (EndOpBuffer) оставлял бы их в очереди —
			// пережившая откат запись ушла бы в журнал СЛЕДУЮЩЕЙ применённой команды и
			// разошлась с миром при краш-реплее. Не бросает: Count + MpLog (сквозной
			// try/catch) + Clear — контракт лестницы ниже сохраняется
			VoxelTycoonMP.Patches.TrackBuildSync.DiscardDeferredRebuildJournals();
			if (!outcomeSettled)
			{
				// та же лестница, что у общего пути сбоя: без неё исключение оставляло
				// журнал открытым, а мутированный мир — без отката и пометки. Сама она
				// не бросает: Rollback глотает внутренние сбои, MpTaint ставит Active
				// до первого рискованного вызова, MpLog — сквозной try/catch
				if (MutationJournal.Rollback())
				{
					MpLog.Info($"OPSTREAM op seq={netMessage.OpSeq} rolled back — post-processing failure");
				}
				else
				{
					MpTaint.Begin(
						$"пост-обработка операции {netMessage.Type} seq={netMessage.OpSeq} изменила мир и упала, откат не удался: {postError.Message}");
				}
			}
			// аварийный путь заканчивается тем же терминальным ack, что и обычный: во всех
			// достижимых сюда ветках операция в итоге НЕ применена (откат/тайнт/отказ
			// с выброшенным буфером), а ack общего пути не отправлялся — он последний
			// оператор try и сам не бросает. Без этого клиент выясняет исход лишь таймаутом
			// Unknown (5–30с) и опросом OutcomeQuery. Причина — переживающий EndOp исход
			// операции, иначе generic apply_error
			CommandPipeline.SendAck(Net, peerKey, netMessage, NetSession.OpResultCodes.Rejected,
				OperationStreams.WorldSeq, MpOpContext.PartialReason ?? MpOpContext.RejectReason ?? "apply_error");
		}
		finally
		{
			MutationJournal.Close();
		}
	}

	// Клиент: подтверждение мира обработано без исключения — сломанное применение уводит
	// в восстановление, чистое снимает ожидающую команду и двигает WorldSeq, отложенное
	// встаёт в очередь повторного применения.
	private static void FinishClientConfirmation(NetMessage netMessage, string json, bool handledOk)
	{
		if (MpOpContext.ResolveResult(handledOk) == ApplyResult.Failed)
		{
			WorldRecovery.BreakClientApply(MpOpContext.PartialReason ?? MpOpContext.RejectReason ?? "apply error");
		}
		if (!MpOpContext.RejectedThisOp && !MpOpContext.ApplyDeferred && !MpOpContext.PartialApply && !WorldRecovery.ClientApplyBroken)
		{
			PokeDeferredConfirmations();
			if (PendingCommands.IsOwnConfirmation(netMessage, MultiplayerState.ClientJoinNonce, MultiplayerState.MyPlayerId))
			{
				PendingCommands.OnConfirmed(netMessage.OpSeq, netMessage.Type);
			}
			if (netMessage.WorldSeq > MultiplayerState.ClientWorldSeq)
			{
				MultiplayerState.ClientWorldSeq = netMessage.WorldSeq;
			}
		}
		else if (!Net.IsHost && MpOpContext.ApplyDeferred)
		{
			MpLog.Dbg($"PENDING apply deferred ({netMessage.Type} seq={netMessage.OpSeq}): {MpOpContext.DeferReason}");
			EnqueueDeferredConfirmation(json);
		}
	}

	private void LogHostHealth(float pumpStartedAt, int inboxMessagesProcessed)
	{
		if (Net == null || !Net.IsHost)
		{
			return;
		}
		float hostPumpMs = (Time.realtimeSinceStartup - pumpStartedAt) * 1000f;
		if (hostPumpMs > _hostPumpMaxMs)
		{
			_hostPumpMaxMs = hostPumpMs;
		}
		if (inboxMessagesProcessed > _hostPumpMaxBatch)
		{
			_hostPumpMaxBatch = inboxMessagesProcessed;
		}
		float now = Time.unscaledTime;
		_hostHealthFrames++;
		if (now - _lastHostHealthLogAt > 30f)
		{
			float windowSeconds = Math.Max(0.01f, now - _lastHostHealthLogAt);
			_lastHostHealthLogAt = now;
			// FPS хоста и темп позиционного потока: отправка позиций учащается со скоростью
			// игры (HostSendIntervalSeconds), но не чаще кадров — ниже FPS темп и ниже
			float hostFps = _hostHealthFrames / windowSeconds;
			long posQueued = _vehicleSync.Positions.HostSnapshotsQueued;
			float posPacketsPerSecond = (posQueued - _hcPosQueuedLast) / windowSeconds;
			_hcPosQueuedLast = posQueued;
			_hostHealthFrames = 0;
			MpLog.Info(
				$"HOST HEALTH: gc gen0/30s={GC.CollectionCount(0) - _hcG0} gen1/30s={GC.CollectionCount(1) - _hcG1} "
					+ $"gen2/30s={GC.CollectionCount(2) - _hcG2} heap={GC.GetTotalMemory(forceFullCollection: false) / 1048576}MB");
			_hcG0 = GC.CollectionCount(0);
			_hcG1 = GC.CollectionCount(1);
			_hcG2 = GC.CollectionCount(2);
			MpLog.Info(
				$"HOST HEALTH: fps={hostFps:0.0} posPkt/s={posPacketsPerSecond:0.0} inboxLeft={Net.Inbox.Count} maxBatch={_hostPumpMaxBatch}/100 maxPumpMs={_hostPumpMaxMs:0} "
					+ $"outbox={NetSession.DescribeOutboxHealth() ?? "?"} tx30s={NetSession.DescribeTraffic()}");
			_hostPumpMaxMs = 0f;
			_hostPumpMaxBatch = 0;
		}
	}

	// треки-подтверждение касается всех сегментов кадра
	private static void NoteWorldTouchedTracks(NetMessage msg)
	{
		if (msg == null || msg.TrackSegments == null || msg.WorldSeq <= 0)
		{
			return;
		}
		for (int i = 0; i < msg.TrackSegments.Length; i++)
		{
			var seg = msg.TrackSegments[i];
			if (seg != null)
			{
				NoteWorldTouched($"{seg.AssetId}@{seg.X},{seg.Y},{seg.Z}", msg.WorldSeq);
			}
		}
	}

	// служебные типы World-полосы, не являющиеся подтверждениями мира
	private static bool IsServiceWorldType(MsgType t)
	{
		// ack-кадры НЕсут текущий WorldSeq хоста — сразу после джойна
		// он равен S, и граница входа молча ДРОПАЛА отказы/needs-refresh/join-gate:
		// игрок не видел причину, ретрай needs-refresh не случался. Подтверждения
		// мира (BuildConfirmed и пр.) дропаются границей как раньше — они в сейве.
		return t is MsgType.DependencyStatus
			or MsgType.DependencyQuery
			or MsgType.OperationSummary
			or MsgType.VersionSync
			or MsgType.PermissionSync
			or MsgType.PartyRules
			or MsgType.OperationResult
			or MsgType.ActionDenied;
	}

	private static void FlushGhostRelay()
	{
		if (Time.unscaledTime - _lastGhostRelayFlush < 0.1f)
		{
			return;
		}
		_lastGhostRelayFlush = Time.unscaledTime;
		lock (_ghostRelayLock)
		{
			if (_ghostRelayLatest.Count == 0)
			{
				return;
			}
			// снимок в переиспользуемый буфер под локом (как раньше — свежей копией):
			// хендлеры ждут, пока словарь не очищен; буфер живёт только до конца флеша
			_ghostRelayFlushBatch.Clear();
			_ghostRelayFlushBatch.AddRange(_ghostRelayLatest);
			_ghostRelayLatest.Clear();
		}
		foreach (var peerObject in NetSession.PeerObjects)
		{
			// призраки стройки — только допущенному соединению (после Hello)
			if (!NetSession.AcceptsSessionState(peerObject.Key))
			{
				continue;
			}
			_ghostRelayPeerGhosts.Clear();
			foreach (var queued in _ghostRelayFlushBatch)
			{
				if (queued.Key != peerObject.Key)
				{
					_ghostRelayPeerGhosts.Add(queued.Value);
				}
			}
			if (_ghostRelayPeerGhosts.Count == 1)
			{
				NetSession.SendToPeerKey(peerObject.Key, _ghostRelayPeerGhosts[0]);
				continue;
			}
			if (_ghostRelayPeerGhosts.Count > 1)
			{
				NetSession.SendToPeerKey(peerObject.Key, MpJson.Serialize(new NetMessage
				{
					Type = MsgType.BuildGhostSync,
					GhostJsonBatch = _ghostRelayPeerGhosts.ToArray()
				}));
			}
		}
		// ссылки на чужие ghost-JSON не переживают флеш (ёмкость списков остаётся
		// для переиспользования — аллокаций на следующем флеше нет)
		_ghostRelayFlushBatch.Clear();
		_ghostRelayPeerGhosts.Clear();
	}

	private void LogPosHealthHost()
	{
		float now = Time.unscaledTime;
		if (now - _lastPosHealthLogAt < 30f)
		{
			return;
		}
		_lastPosHealthLogAt = now;
		try
		{
			var positions = _vehicleSync.Positions;
			MpLog.Info(
				$"POS HEALTH(host): queued={positions.HostSnapshotsQueued} estBytesQueued={positions.HostBytesQueued} | "
					+ $"materialized={NetSession.PositionPacketsMaterialized} sentBytes={NetSession.PositionBytesSent} "
					+ $"vehiclesSum={NetSession.PositionPacketVehicleSum} droppedByCollapse={NetSession.PositionSnapshotsDropped} "
					+ $"outbox={NetSession.DescribeOutboxHealth() ?? "?"} tx30s={NetSession.DescribeTraffic()} | interest: "
					+ $"{positions.HostInterestSummary ?? ""}");
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"LogPosHealthHost failed: {ex.Message}");
		}
	}

	private void LogPosHealthClient()
	{
		float now = Time.unscaledTime;
		if (now - _lastPosHealthLogAt < 30f)
		{
			return;
		}
		_lastPosHealthLogAt = now;
		try
		{
			var positions = _vehicleSync.Positions;
			MpLog.Info(
				$"POS HEALTH(client): rx={positions.ClientPacketsReceived} empty={positions.ClientEmptyPackets} staleDiscarded={positions.ClientStaleDiscarded} "
					+ $"foreignWorld={positions.ClientForeignWorldDiscarded} interpolated={positions.ClientInterpolated} "
					+ $"extrapolated={positions.ClientExtrapolated} chainFallbacks={positions.ClientChainFallbacks} tail={positions.ClientTailBad}/{positions.ClientTailChecks}:{positions.ClientTailWorst:0.0} headBad={positions.ClientHeadBad} headWorst={positions.ClientHeadWorst:0.0} headMean={positions.ClientHeadMean:0.00} catchups={positions.ClientCatchups}/{positions.ClientAheadHolds} "
					+ $"forkStops={positions.ClientForkStops} hardCorrections={positions.ClientHardCorrections} "
				+ $"reversalHolds={positions.ClientReversalHolds} jumps={positions.ClientJumps} maxJump={positions.ClientMaxJump:0.0}m "
					+ $"renderDelay={positions.ClientRenderDelayMs}ms clockOffset={positions.ClientClockOffsetMs}ms "
					+ $"arrivalMedian={positions.ClientMedianArrivalGapMs:0}ms "
					+ $"lastProc={positions.ClientLastProcessingMs:0.0}ms inboxPending={NetSession.PositionInbox.Count}");
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"LogPosHealthClient failed: {ex.Message}");
		}
	}

	private void TickMultiplayerUi()
	{
		try
		{
			SessionHud.Ensure();
			PresenceMarkers.Ensure();
			if (!Net.IsHost)
			{
				ActionIndicators.Ensure();
				WorldRecovery.Tick();
				// клиентский кэш выключен (ClientCacheEnabled = false) — компилятор вырезает
				// вызов целиком, траты на клиент-кадр нет; перевключение одним const
				// оживит ветку без правок здесь (контракт — SaveManager_Save_Patch)
				if (MultiplayerState.ClientCacheEnabled)
				{
					TryConvergedClientCacheSave();
				}
				PingSync.UpdateClient(Net);
				StatsSync.ClientRequestFullIfNeeded();
			}
			else
			{
				if (Time.unscaledTime >= _nextPlayersSync)
				{
					_nextPlayersSync = Time.unscaledTime + 1f;
					PlayerRegistry.SetSelf(MpSettings.DisplayName, $"#{ColorUtility.ToHtmlStringRGB(MpSettings.PlayerColorOrAuto)}");
					if (Time.unscaledTime >= _nextHostPingProbe)
					{
						_nextHostPingProbe = Time.unscaledTime + 2f;
						PingSync.HostTickProbes(Net, PlayerRegistry.PeerKeys());
					}
					if (Net.HasAudience())
					{
						foreach (int peerKey in PlayerRegistry.PeerKeys())
						{
							// per-peer: настоящий GUID личности в ростере виден только
							// самому владельцу записи (см. PlayerRegistry.HostToMessage)
							var partyState = PlayerRegistry.HostToMessage(peerKey);
							try
							{
								AppendPlayerAttempts(partyState);
							}
							catch (Exception ex)
							{
								MpLog.Dbg($"ModEntry.TickMultiplayerUi: AppendPlayerAttempts failed: {ex.Message}");
							}
							partyState.PlayerId = PlayerRegistry.PlayerIdOfPeer(peerKey);
							NetSession.SendToPeerKey(peerKey, MpJson.Serialize(partyState));
						}
					}
					else
					{
						PlayerRegistry.HostBuildSnapshot();
					}
				}
				TickAutosave();
			}
			TickHotkeys();
		}
		catch (Exception uiError)
		{
			MpLog.Dbg($"TickMultiplayerUi failed: {uiError.Message}");
		}
	}

	private void TickAutosave()
	{
		int autosaveMinutes = MpMeta.Current.AutosaveMinutes;
		// Хост-автосейв мода работает и без аудитории: пока раздача включена,
		// ванильный TryAutosave подавлен, и иначе одиночное ожидание гостя
		// осталось бы вообще без автосейва.
		if (autosaveMinutes <= 0 || MpTaint.Active || Net == null || !Net.IsActive || !Net.IsHost || Time.unscaledTime < _nextAutosaveCheck)
		{
			return;
		}
		_nextAutosaveCheck = Time.unscaledTime + 30f;
		if (_lastAutosaveAt <= 0f || Time.unscaledTime - _lastAutosaveAt >= autosaveMinutes * 60f)
		{
			if (_lastAutosaveAt <= 0f)
			{
				_lastAutosaveAt = Time.unscaledTime;
				return;
			}
			_lastAutosaveAt = Time.unscaledTime;
			HostSaveNow();
		}
	}

	private void TickHotkeys()
	{
		if (MpUi.IsTyping)
		{
			return;
		}
		try
		{
			if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))
			{
				if (MpSettings.Data.ShowChat)
				{
					ChatWindow.Toggle();
				}
			}
			else if (Input.GetKeyDown(KeyCode.Tab) && Input.GetKey(KeyCode.LeftControl))
			{
				PlayersWindow.Open();
			}
			else if (Input.GetKeyDown(KeyCode.Q) && Input.GetKey(KeyCode.LeftAlt))
			{
				PresenceMarkers.SendLookHere();
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"TickHotkeys failed: {ex.Message}");
		}
	}

	// Мостик бинарного пакета груза в обычный хендлер. Сообщение и «широкие» массивы
	// (все, кроме массивов id) переиспользуются между пакетами: батчи идут почти
	// каждым кадром хоста (FlushHost без частотного гейта), и свежие 6–9 массивов
	// на пакет — постоянный мусор в кадровом пути. Массивы id обязаны быть точной
	// длины — с них читатель батча (ConveyorSync.HandleCargoBatch) берёт счётчик
	// (Length/foreach); остальные массивы он адресует только индексами ниже счётчика
	// под защитой «i < Length» (тот же контракт, что у JSON-батча с отсутствующими
	// массивами), поэтому им достаточно ёмкости, а не точного размера.
	internal static void HandleCargoBinary(byte[] payload)
	{
		try
		{
			if (!CargoBatchBinary.TryUnpack(payload, out var spawns, out var despawns))
			{
				MpLog.Error($"CargoBin: unpack failed ({payload.Length}B)");
				return;
			}
			_cargoBatchMessage ??= new NetMessage
			{
				Type = MsgType.ConveyorCargoBatch
			};
			var message = _cargoBatchMessage;
			int spawnCount = spawns?.Length ?? 0;
			int despawnCount = despawns?.Length ?? 0;
			message.CargoBatchSeqIds = spawnCount > 0 ? new int[spawnCount] : null;
			message.CargoBatchDespawnIds = despawnCount > 0 ? new int[despawnCount] : null;
			message.CargoBatchItemIds = GrowCargoBuffer(message.CargoBatchItemIds, spawnCount);
			message.CargoBatchPositions = GrowCargoBuffer(message.CargoBatchPositions, spawnCount);
			message.CargoBatchConnections = GrowCargoBuffer(message.CargoBatchConnections, spawnCount);
			message.CargoBatchRevs = GrowCargoBuffer(message.CargoBatchRevs, spawnCount);
			message.CargoBatchKeys = GrowCargoBuffer(message.CargoBatchKeys, spawnCount);
			message.CargoBatchDespawnKeys = GrowCargoBuffer(message.CargoBatchDespawnKeys, despawnCount);
			message.CargoBatchDespawnRevs = GrowCargoBuffer(message.CargoBatchDespawnRevs, despawnCount);
			for (int i = 0; i < spawnCount; i++)
			{
				message.CargoBatchSeqIds[i] = spawns[i].SeqId;
				message.CargoBatchItemIds[i] = spawns[i].ItemId;
				message.CargoBatchPositions[i] = spawns[i].Position;
				message.CargoBatchConnections[i] = spawns[i].Connection;
				message.CargoBatchRevs[i] = spawns[i].Rev;
				message.CargoBatchKeys[i] = spawns[i].SegmentKey;
			}
			for (int i = 0; i < despawnCount; i++)
			{
				message.CargoBatchDespawnIds[i] = despawns[i].SeqId;
				message.CargoBatchDespawnKeys[i] = despawns[i].SegmentKey;
				message.CargoBatchDespawnRevs[i] = despawns[i].Rev;
			}
			Conveyor?.Handle(message);
		}
		catch (Exception ex)
		{
			MpLog.Error($"HandleCargoBinary failed: {ex.Message}");
		}
	}

	// Ёмкость переиспользуемого массива мостика груза: растёт с запасом (х2 от
	// текущей), пустая пачка (size=0) буфер не трогает — читатель его не адресует.
	// После выхода на самую крупную пачку (128 спавнов / 256 деспавнов) аллокаций нет
	private static T[] GrowCargoBuffer<T>(T[] current, int size)
	{
		if (size <= 0)
		{
			return current;
		}
		if (current != null && current.Length >= size)
		{
			return current;
		}
		return new T[Math.Max(size, (current?.Length ?? 0) * 2)];
	}
}
