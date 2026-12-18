using System;
using System.Collections.Generic;

namespace VoxelTycoonMP;

/// <summary>Расчёты удовлетворённости контракта, не зависящие от игры (проверяются тестами).</summary>
public static class ContractMath
{
	public const float FullFill = 0.75f;

	public const float HalfFill = 0.40f;

	/// <summary>Множитель прироста за поставку по заполненности машины в начале разгрузки:
	/// полная — весь прирост, половинная — половина, почти пустая — четверть. Штрафов нет.</summary>
	public static float FillFactor(float fill)
	{
		if (fill >= FullFill)
		{
			return 1f;
		}
		return fill >= HalfFill ? 0.5f : 0.25f;
	}

	/// <summary>Типичный интервал между визитами (медиана); 0 — данных мало.</summary>
	public static double TypicalInterval(IList<double> visitDays)
	{
		if (visitDays == null || visitDays.Count < 4)
		{
			return 0.0;
		}
		var intervals = new List<double>(visitDays.Count - 1);
		for (int i = 1; i < visitDays.Count; i++)
		{
			intervals.Add(Math.Max(0.0, visitDays[i] - visitDays[i - 1]));
		}
		intervals.Sort();
		int middle = intervals.Count / 2;
		return intervals.Count % 2 == 1 ? intervals[middle] : (intervals[middle - 1] + intervals[middle]) / 2.0;
	}

	/// <summary>Пауза, после которой считаем сбоем графика: вдвое длиннее обычной, но не короче суток.</summary>
	public static double ScheduleFailureThreshold(double typicalInterval)
	{
		return Math.Max(1.0, 2.0 * typicalInterval);
	}
}
