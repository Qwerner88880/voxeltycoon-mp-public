using System;

namespace VoxelTycoonMP;

// Гистограмма миллисекунд с постоянным числом корзин: значения кадра не копятся, память не растёт.
// Корзины растут в 1,08 раза, поэтому p95 точен примерно до 8% на любом масштабе.
internal sealed class MetricsHistogram
{
	private const int BucketCount = 160;

	private const double First = 0.01;

	private const double Ratio = 1.08;

	private readonly int[] _buckets = new int[BucketCount];

	private double _sum;

	public int Count { get; private set; }

	public double Max { get; private set; }

	public double Sum => _sum;

	public double Mean => Count == 0 ? double.NaN : _sum / Count;

	public void Add(double ms)
	{
		int index = ms <= First ? 0 : 1 + (int)(Math.Log(ms / First) / Math.Log(Ratio));
		_buckets[Math.Min(index, BucketCount - 1)]++;
		_sum += ms;
		Count++;
		if (ms > Max)
		{
			Max = ms;
		}
	}

	/// <summary>Верхняя граница корзины, в которой набирается доля share (0..1); не больше максимума.</summary>
	public double Percentile(double share)
	{
		if (Count == 0)
		{
			return double.NaN;
		}
		int need = (int)Math.Ceiling(Count * share);
		int seen = 0;
		for (int i = 0; i < BucketCount - 1; i++)
		{
			seen += _buckets[i];
			if (seen >= need)
			{
				return Math.Min(First * Math.Pow(Ratio, i), Max);
			}
		}
		return Max;
	}

	public void Reset()
	{
		Array.Clear(_buckets, 0, BucketCount);
		_sum = 0;
		Count = 0;
		Max = 0;
	}
}
