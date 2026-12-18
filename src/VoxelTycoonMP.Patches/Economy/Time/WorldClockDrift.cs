using System;

namespace VoxelTycoonMP.Patches;

/// <summary>Оценка дрейфа мировых часов клиента относительно хоста.
/// EWMA скорости роста ошибки по heartbeat'ам (3с); между heartbeat'ами
/// ошибка подгоняется плавно с ограниченной скоростью (никогда не перелетает:
/// поправка всегда меньше текущей ошибки). Шаг — только при |err| > порога
/// или force. Мёртвая зона отсекает джиттер.</summary>
public sealed class WorldClockDrift
{
	private const double StepThreshold = 1.0;

	private const double Deadband = 0.05;

	private const double MaxChasePerSecond = 0.10;

	private const double MinChasePerSecond = 0.02;

	private const float EwmaAlpha = 0.25f;

	private double _lastError;

	private float _lastRealAt = -1f;

	private double _ratePerSecond;

	// Оценка инициализирована: первая принятая проба может быть ровно 0.0
	// (идеальный синхрон), поэтому бутстрап проверяет флаг, а не значение.
	private bool _hasRate;

	private float _lastApplyAt = -1f;

	// Сумма применённых коррекций между наблюдениями: без неё обратная связь
	// (погоня) скрывает истинный дрейф от измерителя — оценка занижается.
	private double _appliedSinceObserve;

	public bool HasBaseline { get; private set; }

	/// <summary>EWMA-оценка: на сколько мировых-секунд в секунду реального
	/// времени клиент отстаёт (положительно) от хоста.</summary>
	public double RatePerSecond => _ratePerSecond;

	public void Reset()
	{
		HasBaseline = false;
		_lastError = 0.0;
		_lastRealAt = -1f;
		_ratePerSecond = 0.0;
		_hasRate = false;
		_lastApplyAt = -1f;
		_appliedSinceObserve = 0.0;
	}

	/// <summary>Зафиксировать наблюдение ошибки (hostWorldTime - localWorldTime).</summary>
	public void Observe(double errorWorldSeconds, float realNow)
	{
		if (!HasBaseline)
		{
			HasBaseline = true;
			_lastError = errorWorldSeconds;
			_lastRealAt = realNow;
			return;
		}
		float elapsed = realNow - _lastRealAt;
		if (elapsed < 1f)
		{
			return;
		}
		double observedRate = (errorWorldSeconds - _lastError + _appliedSinceObserve) / elapsed;
		_appliedSinceObserve = 0.0;
		_ratePerSecond = _hasRate ? (EwmaAlpha * observedRate + (1.0 - EwmaAlpha) * _ratePerSecond) : observedRate;
		_hasRate = true;
		if (_ratePerSecond > MaxChasePerSecond)
		{
			_ratePerSecond = MaxChasePerSecond;
		}
		else if (_ratePerSecond < 0.0 - MaxChasePerSecond)
		{
			_ratePerSecond = 0.0 - MaxChasePerSecond;
		}
		_lastError = errorWorldSeconds;
		_lastRealAt = realNow;
	}

	/// <summary>Решение: сколько добавить к offset сейчас.
	/// force или |err| > StepThreshold — полный шаг (как раньше);
	/// иначе плавная погоня со скоростью max(|rate|, MinChase), не более |err|;
	/// в мёртвой зоне — ноль.</summary>
	public double Decide(double errorWorldSeconds, bool force, float realNow)
	{
		double absError = Math.Abs(errorWorldSeconds);
		if (force || absError > StepThreshold)
		{
			_lastApplyAt = realNow;
			_appliedSinceObserve += errorWorldSeconds;
			return errorWorldSeconds;
		}
		if (absError <= Deadband || !HasBaseline)
		{
			return 0.0;
		}
		float sinceLastApply = (realNow > _lastApplyAt && _lastApplyAt >= 0f) ? (realNow - _lastApplyAt) : 1f;
		double chaseRate = Math.Abs(_ratePerSecond);
		if (chaseRate < MinChasePerSecond)
		{
			chaseRate = MinChasePerSecond;
		}
		double maxStep = chaseRate * sinceLastApply + absError * 0.1;
		_lastApplyAt = realNow;
		double correction = maxStep >= absError ? errorWorldSeconds : (Math.Sign(errorWorldSeconds) * maxStep);
		_appliedSinceObserve += correction;
		return correction;
	}
}
