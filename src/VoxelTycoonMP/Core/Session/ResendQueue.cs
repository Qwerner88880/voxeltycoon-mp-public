using System;
using System.Collections.Generic;

namespace VoxelTycoonMP;

/// <summary>Повторная рассылка состояния по частям. Сбой одной части не мешает остальным; несработавшая остаётся
/// до следующей попытки, и ждать её приходится всё дольше.</summary>
internal sealed class ResendQueue
{
	internal const float FirstPauseSeconds = 10f;

	internal const float LongestPauseSeconds = 160f;

	private readonly List<(string Name, Action Send)> _parts = new();

	private float _pause = FirstPauseSeconds;

	private float _nextAt;

	internal int Count => _parts.Count;

	internal bool Ready(float now)
	{
		return now >= _nextAt;
	}

	internal void Clear()
	{
		_parts.Clear();
	}

	internal void Add(string name, Action send)
	{
		_parts.Add((name, send));
	}

	/// <summary>Отправить всё, что ждёт. Возвращает, сколько частей не ушло.</summary>
	internal int Run(float now, Action<string, Exception> onFailure)
	{
		var parts = _parts.ToArray();
		_parts.Clear();
		foreach (var part in parts)
		{
			try
			{
				part.Send();
			}
			catch (Exception ex)
			{
				_parts.Add(part);
				onFailure(part.Name, ex);
			}
		}
		_pause = _parts.Count == 0 ? FirstPauseSeconds : Math.Min(_pause * 2, LongestPauseSeconds);
		_nextAt = now + _pause;
		return _parts.Count;
	}
}
