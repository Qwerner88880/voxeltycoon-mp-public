using System.Collections.Generic;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Высота земли там, где её меняли. Потерянную правку рельефа больше никто не возвращает: постоянно его не
/// рассылают. Вода сюда не входит — только земля под ней.</summary>
internal sealed class TerrainLinks : LinkKind
{
	private static readonly WorldSessionData<TouchedCells> World = new();

	internal override string Name => "land";

	internal override string Title => "рельеф";

	// одна правка выравнивает сразу сотни клеток
	internal override int RepairsPerAnswer => 1000;

	internal static void Reset()
	{
		World.Reset();
	}

	/// <summary>Игра сейчас изменит высоту клетки.</summary>
	internal static void Touch(int x, int z)
	{
		var net = ModEntry.Net;
		// повтор журнала при входе — часть загрузки мира, а не новая правка
		if (net != null && net.IsActive && !ModEntry.ReplayingJournal)
		{
			World.Current.Touch(x, z, GroundAt);
		}
	}

	internal override bool Scan(LinkDigest digest)
	{
		World.Current.Refresh(GroundAt);
		World.Current.AddTo(digest);
		return true;
	}

	internal override HashSet<string> ItemsIn(HashSet<int> parts)
	{
		World.Current.Refresh(GroundAt);
		return World.Current.ItemsIn(parts);
	}

	internal override void Compare(HashSet<string> host, HashSet<string> local, List<string> missing, List<string> extra)
	{
		World.Current.Compare(host, local, missing, extra, GroundAt);
	}

	internal override void Repair(List<string> missing, List<string> extra)
	{
		bool suppressed = TerrainSync.SuppressCapture;
		TerrainSync.SuppressCapture = true;
		try
		{
			foreach (string item in missing)
			{
				if (TouchedCells.TryParse(item, out int x, out int z, out int height))
				{
					WorldManagerHeightHelper.Restore(x, z, height);
				}
			}
			foreach (string item in extra)
			{
				if (TouchedCells.TryParse(item, out int x, out int z, out _))
				{
					WorldManagerHeightHelper.Restore(x, z, World.Current.BeforeOf(x, z));
				}
			}
		}
		finally
		{
			TerrainSync.SuppressCapture = suppressed;
		}
	}

	private static int GroundAt(int x, int z)
	{
		try
		{
			return Manager<WorldManager>.Current.GetGroundHeight(new Xz(x, z));
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("TerrainLinks.GroundAt", swallowed);
			return int.MinValue;
		}
	}
}
