using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Живой прогон стенда в загруженном мире: часы прогона, сценарий, камера, сердцебиение и выход по таймеру.
// Живёт вместе с ModEntry: следующий мир начинает отсчёт заново.
internal sealed class LiveTestWorld
{
	private readonly ReconnectDriver _reconnect;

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

	internal LiveTestWorld(ReconnectDriver reconnect)
	{
		_reconnect = reconnect;
	}

	internal LiveTestScript Script => _liveTestScript;

	// Живой прогон, мировая копия: хост ставит скорость мира, обе стороны пишут сердцебиение и
	// скриншоты в папку прогона. Гость закрывается по таймеру от момента готовности, хост —
	// от старта мира (обвязка даёт ему запас на вход гостя)
	internal void TickLiveTest()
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
			if (hostTimeIsUp && elapsed > _liveTestBeatAt)
			{
				// гость мог записать свой последний снимок только что, а у хоста до следующего ещё доли секунды:
				// без этого последний снимок гостя сверялся бы со снимком хоста десятисекундной давности
				_liveTestScript?.Snapshot(elapsed, "beat");
			}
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

	// Доставка строк хоста наблюдателю доставки (сторона гостя): созданному драйверу — сразу,
	// ещё не созданному — в буфер с потолком: изменённый отправитель не должен разрастать очередь
	internal void FeedLiveTestLogShare(string logText, bool history)
	{
		if (LiveTest.IsHost || string.IsNullOrEmpty(logText))
		{
			return;
		}
		if (_liveTestScript != null)
		{
			_liveTestScript.OnSharedChunk(logText, history);
			return;
		}
		if (_liveTestPendingShareChunks.Count < 64)
		{
			_liveTestPendingShareChunks.Add((logText, history));
		}
	}
}
