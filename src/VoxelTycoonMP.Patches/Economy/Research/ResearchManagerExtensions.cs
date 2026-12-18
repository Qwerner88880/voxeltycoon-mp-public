using System.Collections.Generic;

namespace VoxelTycoonMP.Patches;

// Сброс кэша завершённых исследований после изменения.
public static class ResearchManagerExtensions
{
	private static readonly Dictionary<int, bool> IsCompletedCache = new();

	internal static void InvalidateCache()
	{
		lock (IsCompletedCache)
		{
			IsCompletedCache.Clear();
		}
	}
}
