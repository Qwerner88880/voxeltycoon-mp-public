using System;

namespace VoxelTycoonMP.Patches;

// Идущий сейчас захват стройки путей (null — стройка не идёт).
internal static class TrackCapture
{
	[ThreadStatic]
	internal static TrackBuildSync.Snapshot Current;
}
