namespace VoxelTycoonMP;

// Виды кадров сети, сведённые к группам показателей (номера видов — NetSession.FrameKind*).
internal static class WireGroups
{
	internal const int Commands = 0;

	internal const int Positions = 1;

	internal const int Cargo = 2;

	internal const int Cursors = 3;

	internal const int Save = 4;

	internal const int Count = 5;

	public static int Of(int kind)
	{
		switch (kind)
		{
			case 3: return Save;
			case 4:
			case 5: return Positions;
			case 6: return Cargo;
			case 7: return Cursors;
			default: return Commands;
		}
	}
}
