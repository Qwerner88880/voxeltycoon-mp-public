using System.Collections.Generic;

namespace VoxelTycoonMP;

// Рост памяти по самым низким точкам: сразу после сборки мусора занято только нужное. Пила между
// сборками и догрузка мира в первые минуты об утечке ничего не говорят.
internal sealed class MemoryTrend
{
	internal const double WarmUpMinutes = 3;

	internal const double SpanMinutes = 3;

	internal const double ReadyMinutes = 10;

	private readonly Queue<(double At, double Mb)> _recent = new();

	private (double At, double Mb) _early = (0, double.MaxValue);

	/// <summary>Учесть занятую память; вернуть рост в МБ за минуту или NaN, пока партия слишком короткая.</summary>
	public double Add(double minutes, double usedMb)
	{
		if (minutes < WarmUpMinutes)
		{
			return double.NaN;
		}
		if (minutes < WarmUpMinutes + SpanMinutes)
		{
			_early = usedMb < _early.Mb ? (minutes, usedMb) : _early;
		}
		_recent.Enqueue((minutes, usedMb));
		while (_recent.Peek().At < minutes - SpanMinutes)
		{
			_recent.Dequeue();
		}
		if (minutes < ReadyMinutes || _early.Mb == double.MaxValue)
		{
			return double.NaN;
		}
		var low = _recent.Peek();
		foreach (var point in _recent)
		{
			low = point.Mb < low.Mb ? point : low;
		}
		return (low.Mb - _early.Mb) / (low.At - _early.At);
	}
}
