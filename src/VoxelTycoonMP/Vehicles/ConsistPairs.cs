using System;

namespace VoxelTycoonMP;

// Какой старый вагон остаётся на каком месте нового состава.
internal static class ConsistPairs
{
	/// <summary>Для каждого места нового состава — номер старого вагона или -1. Порядок вагонов не меняется.
	/// Оставляем как можно больше вагонов, а из равных вариантов — где больше вагонов с прежним грузом.
	/// Раньше место искало такой же груз по всему поезду и забирало дальний вагон, а смена груза
	/// доставалась соседнему.</summary>
	internal static int[] InOrder(int oldCount, int newCount, Func<int, int, bool> fits, Func<int, int, bool> sameCargo)
	{
		int keptWeight = Math.Min(oldCount, newCount) + 1;
		var gain = new int[oldCount, newCount];
		var best = new int[oldCount + 1, newCount + 1];
		for (int i = oldCount - 1; i >= 0; i--)
		{
			for (int j = newCount - 1; j >= 0; j--)
			{
				gain[i, j] = !fits(i, j) ? 0 : keptWeight + (sameCargo(i, j) ? 1 : 0);
				int apart = Math.Max(best[i + 1, j], best[i, j + 1]);
				best[i, j] = gain[i, j] == 0 ? apart : Math.Max(apart, gain[i, j] + best[i + 1, j + 1]);
			}
		}
		var pairs = new int[newCount];
		int old = 0;
		for (int place = 0; place < newCount; place++)
		{
			pairs[place] = -1;
			while (old < oldCount && pairs[place] < 0)
			{
				if (gain[old, place] > 0 && best[old, place] == gain[old, place] + best[old + 1, place + 1])
				{
					pairs[place] = old;
				}
				else if (best[old, place] != best[old + 1, place])
				{
					// этот вагон нужен дальше, а здесь встаёт новый
					break;
				}
				old++;
			}
		}
		return pairs;
	}
}
