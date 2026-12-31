using System.Globalization;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon.UI;

namespace VoxelTycoonMP.Ui;

// Карточка «Показатели»: значения последнего окна, обновляются на месте раз в секунду.
public partial class MpSettingsWindow
{
	private const int AboutTab = 2;

	private Text[] _metricValues;

	private float _nextMetricsAt;

	private void AddMetricsCard(Transform root)
	{
		AddLabel(root, "mp_metrics_title");
		_metricValues = new[]
		{
			AddInfoRow(root, MpStrings.Get("mp_metrics_agree"), ""),
			AddInfoRow(root, MpStrings.Get("mp_metrics_vehicle"), ""),
			AddInfoRow(root, MpStrings.Get("mp_metrics_ping"), ""),
			AddInfoRow(root, MpStrings.Get("mp_metrics_down"), ""),
			AddInfoRow(root, MpStrings.Get("mp_metrics_up"), ""),
			AddInfoRow(root, MpStrings.Get("mp_metrics_memory"), ""),
			AddInfoRow(root, MpStrings.Get("mp_metrics_mod_time"), ""),
			AddInfoRow(root, MpStrings.Get("mp_metrics_slow"), "")
		};
		AddToggleRow(root, MpStrings.Get("mp_metrics_record"), MpSettings.Data.RecordMetrics,
			value => MpSettings.Data.RecordMetrics = value, RebuildAbout);
		RefreshMetrics();
	}

	private void TickMetricsCard()
	{
		if (SelectedTab != AboutTab || Time.unscaledTime < _nextMetricsAt)
		{
			return;
		}
		_nextMetricsAt = Time.unscaledTime + 1f;
		RefreshMetrics();
	}

	private void RefreshMetrics()
	{
		if (_metricValues == null || _metricValues[0] == null)
		{
			return;
		}
		var row = MpMetrics.LastRow;
		if (row == null)
		{
			foreach (var text in _metricValues)
			{
				text.text = MpStrings.Get("mp_metrics_none");
			}
			return;
		}
		SetMetric(0, row, Col.AgreePct, Col.MismatchNowS,
			MpStrings.Get("mp_metrics_agree_value", Shown(row, Col.AgreePct), Shown(row, Col.MismatchNowS)));
		SetMetric(1, row, Col.VehErrMeanM, Col.VehJumps,
			MpStrings.Get("mp_metrics_vehicle_value", Shown(row, Col.VehErrMeanM), Shown(row, Col.VehJumps)));
		SetMetric(2, row, Col.RttMs, Col.RttMs, MpStrings.Get("mp_metrics_ms", Shown(row, Col.RttMs)));
		SetMetric(3, row, Col.RxBps, Col.RxBps, MpStrings.Get("mp_metrics_kb", Shown(row, Col.RxBps, 1024)));
		SetMetric(4, row, Col.TxBps, Col.TxBps, MpStrings.Get("mp_metrics_kb", Shown(row, Col.TxBps, 1024)));
		SetMetric(5, row, Col.MemGrowthMbMin, Col.MemGrowthMbMin,
			MpStrings.Get("mp_metrics_memory_value", Shown(row, Col.MonoUsedMb), Shown(row, Col.MemGrowthMbMin)));
		SetMetric(6, row, Col.ModP95Ms, Col.ModP95Ms,
			MpStrings.Get("mp_metrics_mod_value", Shown(row, Col.ModAvgMs), Shown(row, Col.ModP95Ms)));
		MpMetrics.SlowTotals(out long over50, out long over100);
		SetMetric(7, row, Col.Slow50Pct, Col.Slow50Pct, MpStrings.Get("mp_metrics_slow_value", over50, over100));
	}

	private void SetMetric(int index, double[] row, Col first, Col second, string value)
	{
		var verdict = MetricsVerdict.Of(first, row[(int)first]);
		var other = MetricsVerdict.Of(second, row[(int)second]);
		if (other > verdict)
		{
			verdict = other;
		}
		var text = _metricValues[index];
		if (verdict == Verdict.None)
		{
			// столбец неприменим (у хоста нет «своей» ошибки, в первые минуты нет роста памяти)
			text.text = double.IsNaN(row[(int)first]) && first != Col.MemGrowthMbMin ? MpStrings.Get("mp_metrics_none") : value;
			text.color = new Color32(0x22, 0x22, 0x22, 0xff);
			return;
		}
		string word = verdict == Verdict.Bad ? MpStrings.Get("mp_metrics_bad")
			: verdict == Verdict.Warn ? MpStrings.Get("mp_metrics_warn")
			: MpStrings.Get("mp_metrics_ok");
		text.text = value + " · " + word;
		text.color = verdict == Verdict.Bad ? new Color32(0xc0, 0x39, 0x2b, 0xff)
			: verdict == Verdict.Warn ? new Color32(0xb3, 0x6b, 0x00, 0xff)
			: new Color32(0x3f, 0x6b, 0x24, 0xff);
	}

	private static string Shown(double[] row, Col column, double scale = 1)
	{
		double value = row[(int)column];
		return double.IsNaN(value) ? "—" : (value / scale).ToString("0.#", CultureInfo.CurrentCulture);
	}
}
