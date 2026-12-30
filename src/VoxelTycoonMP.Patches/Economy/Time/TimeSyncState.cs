using System;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;
using UnityEngine;

namespace VoxelTycoonMP.Patches;

// Состояние синхронизации времени: скорость и пауза хоста, расхождение мировых часов клиента и плавная его компенсация.
public static class TimeSyncState
{
	// забывается вместе с сетевой игрой: поле в State отдельно сбрасывать не нужно
	private sealed class State
	{
		public float? HostTimeScale;

		public bool? HostForcedPause;

		public bool ApplyingFromNetwork;

		// Дрейф: шаг только при |err| > 1 мировой-секунды или force; между heartbeat'ами —
		// плавная погоня с ограниченной скоростью (никогда не перелетает ноль).
		// с сессией: при повторном заходе в тот же мир WorldInstanceId не меняется и ResetClock не зовётся,
		// а простой между сессиями вошёл бы в первую пробу дрейфом
		public readonly WorldClockDrift Drift = new();
	}

	private static readonly SessionData<State> Session = new();

	public static float? HostTimeScale
	{
		get => Session.Current.HostTimeScale;
		set => Session.Current.HostTimeScale = value;
	}

	public static bool? HostForcedPause
	{
		get => Session.Current.HostForcedPause;
		set => Session.Current.HostForcedPause = value;
	}

	public static bool ApplyingFromNetwork
	{
		get => Session.Current.ApplyingFromNetwork;
		set => Session.Current.ApplyingFromNetwork = value;
	}

	private static readonly FieldInfo OffsetField = typeof(TimeManager).GetField("_offset", BindingFlags.Instance | BindingFlags.NonPublic);

	// FieldRefAccess при каждом вызове компилирует новый делегат — кешируем, как _elapsedRef
	// в Device_Update_Patch. Строится лениво, а не в инициализаторе: если обновление игры
	// переименует поле, исключение уйдёт в catch RefreshControls, а не уронит весь класс
	private static AccessTools.FieldRef<VoxelTycoon.Game.UI.ModernUI.TimeControls,
		VoxelTycoon.Game.UI.ModernUI.TimeControls.TimeScale> _timeScaleRef;

	public static void ResetClock()
	{
		Session.Current.Drift.Reset();
	}

	public static void ApplyWorldClock(double hostWorldTime, bool force = false)
	{
		// мир ещё не создал свой TimeManager — LazyManager.Current молча породил бы
		// менеджер-призрак в сцене меню/загрузки (подробности в ApplyFromHost)
		if (hostWorldTime == 0.0 || OffsetField == null || !LazyManager<TimeManager>.IsInitialized)
		{
			return;
		}
		try
		{
			var timeManager = LazyManager<TimeManager>.Current;
			// хостовое WorldTime снято в момент отправки: пока кадр шёл до клиента (≈ RTT/2),
			// часы хоста ушли вперёд ещё на задержку×скорость (скорость из этого же кадра уже
			// применена выше через ApplyFromHost). Без проекции погоня сводит клиент не к «хосту
			// сейчас», а к «хосту на момент отправки» — систематическое отставание ≈ latency×TimeScale.
			// Пока пинг не измерен (RttMs=0) компенсации нет — поведение прежнее
			double hostTimeNow = hostWorldTime + PingSync.RttMs / 2000.0 * timeManager.TimeScale;
			double error = hostTimeNow - timeManager.WorldTimeAsDouble;
			Session.Current.Drift.Observe(error, Time.realtimeSinceStartup);
			double correction = Session.Current.Drift.Decide(error, force, Time.realtimeSinceStartup);
			if (correction != 0.0)
			{
				OffsetField.SetValue(timeManager, (double)OffsetField.GetValue(timeManager) + correction);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyWorldClock failed: {ex.Message}");
		}
	}

	// Панель скорости хранит свой уровень (Turtle/Llama/Cheetah) отдельно от TimeManager и не следит
	// за его событиями: без этого вызова скорость хоста применялась, а кнопка у клиента не менялась.
	// Внимание: SetTimeScale панели пишет в TimeManager канонический ToFloat(level, paused) —
	// вызывающая сторона обязана переложить точное хостовое значение поверх (см. ApplyFromHost).
	private static void RefreshControls(float timeScale)
	{
		try
		{
			var controls = VoxelTycoon.Game.UI.ModernUI.TimeControls.Current;
			if (controls == null)
			{
				return;
			}
			var level = VoxelTycoon.Game.UI.ModernUI.TimeControls.TimeScale.Turtle;
			if (timeScale >= 7.5f)
			{
				level = VoxelTycoon.Game.UI.ModernUI.TimeControls.TimeScale.Cheetah;
			}
			else if (timeScale >= 3.5f)
			{
				level = VoxelTycoon.Game.UI.ModernUI.TimeControls.TimeScale.Llama;
			}
			bool paused = timeScale <= 0.01f;
			if (paused)
			{
				// на паузе уровень остаётся прежним (как у самой панели)
				_timeScaleRef ??= AccessTools.FieldRefAccess<VoxelTycoon.Game.UI.ModernUI.TimeControls,
					VoxelTycoon.Game.UI.ModernUI.TimeControls.TimeScale>("_timeScale");
				level = _timeScaleRef(controls);
			}
			controls.SetTimeScale(level, paused);
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("TimeSyncState.RefreshControls", swallowed);
		}
	}

	public static void ApplyFromHost(float timeScale, bool forcedPause)
	{
		HostTimeScale = timeScale;
		HostForcedPause = forcedPause;
		// TimeSync из парковки pump'а может прийти раньше, чем мир создаст свой TimeManager:
		// LazyManager.Current молча создал бы менеджер-призрак в сцене меню/загрузки, чей
		// OnUpdate крутит Time.timeScale. Применение подхватит ближайший heartbeat (раз в 3 с)
		if (!LazyManager<TimeManager>.IsInitialized)
		{
			return;
		}
		ApplyingFromNetwork = true;
		try
		{
			var timeManager = LazyManager<TimeManager>.Current;
			// панель — до авторитетных записей: её SetTimeScale кладёт в TimeManager канонический
			// ToFloat(level, paused) (TimeControls.cs:86), и неканоническая скорость хоста
			// (консоль/мод/сейв со скоростью <1) обязана ложиться поверх, а не затираться канонической
			RefreshControls(timeScale);
			timeManager.TimeScale = timeScale;
			timeManager.ForcedPause = forcedPause;
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyFromHost failed: {ex.Message}");
		}
		finally
		{
			ApplyingFromNetwork = false;
		}
	}

	// Обновление 25.12: LightingManager.Hour теперь живёт отдельно от TimeManager и
	// сохраняется в сейв. Хост шлёт час/паузу в каждом TimeSync; клиент не двигает
	// час сам (SetTimeOfDay/HoldTime у клиента заблокированы патчами хоста-авторитета),
	// а здесь только применяет присланное. HoldTime=false оставляет локальное течение
	// времени — между heartbeat (3с) расхождение мало и снова сводится к хосту.
	public static void ApplyLightingFromHost(float hour, bool hold)
	{
		if (hour < 0f || hour >= 24f)
		{
			return;
		}
#if !GAME_089
		var lighting = Manager<LightingManager>.Current;
		if (lighting == null)
		{
			return;
		}
		bool wasApplying = ApplyingFromNetwork;
		ApplyingFromNetwork = true;
		try
		{
			// Hour — публичный сеттер: он же зовёт внутренний SetTimeOfDay(smooth:false).
			// Сеттер Hour ставит HoldTime=true, поэтому после него возвращаем
			// хостовое значение HoldTime (false снова разрешает локальное течение часа).
			lighting.Hour = hour;
			lighting.HoldTime = hold;
		}
		catch (Exception swallowed)
		{
			MpLog.Error($"TimeSyncState.ApplyLightingFromHost: {swallowed.Message}");
		}
		finally
		{
			ApplyingFromNetwork = wasApplying;
		}
#endif
	}
}
