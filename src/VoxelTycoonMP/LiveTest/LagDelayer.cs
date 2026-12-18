using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Живой прогон: искусственная задержка сети. Кадр приходит в мод позже на заданное время;
// дрожание не переставляет кадры — время доставки не раньше предыдущего, как в упорядоченном
// канале, поэтому дрожание выглядит чередованием пачек и пауз, а не перестановкой
internal sealed class LagDelayer : IDisposable
{
	private readonly struct Due
	{
		public readonly long At;

		public readonly Action Deliver;

		public Due(long at, Action deliver)
		{
			At = at;
			Deliver = deliver;
		}
	}

	private readonly object _gate = new();

	private readonly List<Due> _pending = new();

	private readonly ManualResetEventSlim _wake = new(false);

	private readonly Random _random = new();

	private readonly float _baseMilliseconds;

	private readonly float _jitterMilliseconds;

	private long _lastAt;

	private bool _stopping;

	internal LagDelayer(float baseMilliseconds, float jitterMilliseconds)
	{
		_baseMilliseconds = Math.Max(0f, baseMilliseconds);
		_jitterMilliseconds = Math.Max(0f, jitterMilliseconds);
		new Thread(DeliverDue) { IsBackground = true, Name = "VTMP-LiveTestLag" }.Start();
	}

	internal void Schedule(Action deliver)
	{
		float jitter = (float)(_random.NextDouble() * 2.0 - 1.0) * _jitterMilliseconds;
		long at = Stopwatch.GetTimestamp() + (long)((_baseMilliseconds + jitter) * Stopwatch.Frequency / 1000.0);
		lock (_gate)
		{
			if (at < _lastAt)
			{
				at = _lastAt;
			}
			_lastAt = at;
			_pending.Add(new Due(at, deliver));
		}
		_wake.Set();
	}

	public void Dispose()
	{
		lock (_gate)
		{
			_stopping = true;
		}
		_wake.Set();
	}

	private void DeliverDue()
	{
		var ready = new List<Due>();
		while (true)
		{
			long now = Stopwatch.GetTimestamp();
			long next = long.MaxValue;
			ready.Clear();
			lock (_gate)
			{
				if (_stopping)
				{
					return;
				}
				while (_pending.Count > 0 && _pending[0].At <= now)
				{
					ready.Add(_pending[0]);
					_pending.RemoveAt(0);
				}
				if (_pending.Count > 0)
				{
					next = _pending[0].At;
				}
			}
			for (int i = 0; i < ready.Count; i++)
			{
				try
				{
					ready[i].Deliver();
				}
				catch (Exception ex)
				{
					// поток доставки один: потеря исключения здесь остановила бы кадры до конца сессии
					MpLog.Error($"LiveTestLag: frame delivery failed: {ex.Message}");
				}
			}
			int wait = next == long.MaxValue
				? -1
				: (int)Math.Min(int.MaxValue, Math.Max(0L, (next - now) * 1000L / Stopwatch.Frequency + 1L));
			if (_wake.Wait(wait))
			{
				_wake.Reset();
			}
		}
	}
}
