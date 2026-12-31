using System;

namespace VoxelTycoonMP;

internal enum Verdict
{
	None,
	Ok,
	Warn,
	Bad
}

// Пороги «норма / внимание / плохо». Те же числа — в tools/metrics.py и docs/METRICS.md.
internal static class MetricsVerdict
{
	public static Verdict Of(Col column, double value)
	{
		if (double.IsNaN(value))
		{
			return Verdict.None;
		}
		switch (column)
		{
			// чем больше, тем лучше
			case Col.AgreePct:
				return value < 95 ? Verdict.Bad : value < 99 ? Verdict.Warn : Verdict.Ok;
			case Col.MismatchNowS:
			case Col.MismatchMaxS:
				return Above(value, 10, 60);
			case Col.VehErrMeanM:
				return Above(value, 1, 3);
			case Col.VehJumps:
				return Above(value, 1, 3);
			case Col.RttMs:
				return Above(value, 150, 300);
			case Col.TxBps:
			case Col.RxBps:
				return Above(value, 150 * 1024, 600 * 1024);
			case Col.QueueOutboxKb:
				return Above(value, 256, 2048);
			case Col.MemGrowthMbMin:
				return Above(value, 5, 20);
			case Col.ModP95Ms:
				return Above(value, 4, 8);
			// игра с ограничением 30 кадров в секунду — ещё норма: её кадр 33 мс
			case Col.FrameP95Ms:
				return Above(value, 45, 70);
			case Col.Slow50Pct:
				return Above(value, 1, 5);
			default:
				return Verdict.None;
		}
	}

	private static Verdict Above(double value, double warn, double bad)
	{
		return value >= bad ? Verdict.Bad : value >= warn ? Verdict.Warn : Verdict.Ok;
	}

	/// <summary>Худший из показателей окна. Наибольшее расхождение за партию не в счёт: оно помнит прошлое.</summary>
	public static Verdict Overall(double[] row)
	{
		var worst = Verdict.None;
		for (var column = Col.TimeS; column < Col.Count; column++)
		{
			if (column == Col.MismatchMaxS)
			{
				continue;
			}
			var verdict = Of(column, row[(int)column]);
			if (verdict > worst)
			{
				worst = verdict;
			}
		}
		return worst;
	}

	public static string Code(Verdict verdict)
	{
		return verdict == Verdict.Bad ? "bad" : verdict == Verdict.Warn ? "warn" : verdict == Verdict.Ok ? "ok" : "";
	}
}
