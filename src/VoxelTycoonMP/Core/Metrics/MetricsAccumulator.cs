using System;

namespace VoxelTycoonMP;

// Накопитель окна и партии: только арифметика, без Unity и сети.
internal sealed class MetricsAccumulator
{
	internal const double WindowSeconds = 10;

	private readonly MetricsHistogram _frames = new();

	private readonly MetricsHistogram _mod = new();

	private int _slow50;

	private int _slow100;

	private long _allocBytes;

	private double _sectionMaxMs;

	private FrameSection _slowSection;

	private bool _hasCompared;

	private double _comparedSeconds;

	private double _agreedSeconds;

	private double _mismatchNow;

	private double _mismatchMax;

	private readonly MemoryTrend _memory = new();

	public double SessionSeconds { get; private set; }

	public double WindowElapsed { get; private set; }

	public bool WindowReady => WindowElapsed >= WindowSeconds;

	public long Slow50Total { get; private set; }

	public long Slow100Total { get; private set; }

	public double MismatchNowSeconds => _mismatchNow;

	public double MismatchMaxSeconds => _mismatchMax;

	public double AgreePercent => _hasCompared && _comparedSeconds > 0 ? _agreedSeconds * 100 / _comparedSeconds : double.NaN;

	public void AddFrame(double frameMs, double modMs, long allocBytes)
	{
		_frames.Add(frameMs);
		_mod.Add(modMs);
		WindowElapsed += frameMs / 1000;
		SessionSeconds += frameMs / 1000;
		_allocBytes += allocBytes;
		if (frameMs > 50)
		{
			_slow50++;
			Slow50Total++;
		}
		if (frameMs > 100)
		{
			_slow100++;
			Slow100Total++;
		}
	}

	public void NoteSection(FrameSection section, double ms)
	{
		if (ms > _sectionMaxMs)
		{
			_sectionMaxMs = ms;
			_slowSection = section;
		}
	}

	/// <summary>compared — сверка с хостом уже была; mismatch — сейчас есть расхождение.</summary>
	public void NoteAgreement(bool compared, bool mismatch, double seconds)
	{
		if (!compared)
		{
			return;
		}
		_hasCompared = true;
		_comparedSeconds += seconds;
		if (mismatch)
		{
			_mismatchNow += seconds;
			_mismatchMax = Math.Max(_mismatchMax, _mismatchNow);
		}
		else
		{
			_agreedSeconds += seconds;
			_mismatchNow = 0;
		}
	}

	/// <summary>Заполнить столбцы кадра, памяти и согласия, начать новое окно.</summary>
	public string TakeWindow(double[] row, double monoUsedMb)
	{
		double window = WindowElapsed;
		row[(int)Col.TimeS] = SessionSeconds;
		row[(int)Col.WindowS] = window;
		row[(int)Col.Frames] = _frames.Count;
		row[(int)Col.Fps] = window > 0 ? _frames.Count / window : double.NaN;
		row[(int)Col.FrameAvgMs] = _frames.Mean;
		row[(int)Col.FrameP95Ms] = _frames.Percentile(0.95);
		row[(int)Col.FrameMaxMs] = _frames.Max;
		row[(int)Col.ModAvgMs] = _mod.Mean;
		row[(int)Col.ModP95Ms] = _mod.Percentile(0.95);
		row[(int)Col.ModMaxMs] = _mod.Max;
		row[(int)Col.ModSharePct] = _frames.Sum > 0 ? _mod.Sum * 100 / _frames.Sum : double.NaN;
		row[(int)Col.Slow50] = _slow50;
		row[(int)Col.Slow100] = _slow100;
		row[(int)Col.Slow50Pct] = _frames.Count > 0 ? _slow50 * 100.0 / _frames.Count : double.NaN;
		row[(int)Col.SectionMaxMs] = _sectionMaxMs;
		row[(int)Col.ModAllocKbS] = window > 0 ? _allocBytes / 1024.0 / window : double.NaN;
		row[(int)Col.MismatchNowS] = _hasCompared ? _mismatchNow : double.NaN;
		row[(int)Col.MismatchMaxS] = _hasCompared ? _mismatchMax : double.NaN;
		row[(int)Col.AgreePct] = AgreePercent;
		row[(int)Col.MemGrowthMbMin] = _memory.Add(SessionSeconds / 60, monoUsedMb);
		string slowSection = MetricsFrameClock.NameOf(_slowSection);
		_frames.Reset();
		_mod.Reset();
		WindowElapsed = 0;
		_slow50 = _slow100 = 0;
		_allocBytes = 0;
		_sectionMaxMs = 0;
		_slowSection = FrameSection.Outside;
		return slowSection;
	}
}
