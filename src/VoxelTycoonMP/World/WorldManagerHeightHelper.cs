using System;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Чтение и восстановление высоты клетки рельефа.
internal static class WorldManagerHeightHelper
{
	public static int HeightAt(int x, int z)
	{
		try
		{
			return Manager<WorldManager>.Current.GetHeight(new Xz(x, z), false);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("WorldManagerHeightHelper.HeightAt: Xz", swallowed);
			return int.MinValue;
		}
	}

	public static void Restore(int x, int z, int height)
	{
		if (height == int.MinValue)
		{
			// сентинел из HeightAt (сбой чтения при захвате высоты): бросок ломал весь
			// откат MutationJournal — per-entry catch давал skipped>0, Rollback уходил
			// в false ДО цикла возвратов (тайнт + потеря денег). Старую высоту клетки
			// восстановить нечем, но остальной откат и возвраты обязаны пройти;
			// расхождение фиксируем громким логом
			MpLog.Error($"WorldManagerHeightHelper.Restore: no captured height at {x},{z} — cell left as is");
			return;
		}
		Manager<WorldManager>.Current.FlattenHeight(new Xyz(x, height, z), false, false);
	}
}
