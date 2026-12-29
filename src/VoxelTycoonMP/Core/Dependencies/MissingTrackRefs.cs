using System.Collections.Generic;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Какие куски путей из ссылок операции не приехали вместе с ней — их придётся ждать.</summary>
internal static class MissingTrackRefs
{
	internal static void Of(TrackRefDto[] opRefs, TrackSegmentDto[] embedded, out BuildingRefDto[] refs,
		out DependencyRegistry.DepKind[] kinds, out int[] connections)
	{
		List<BuildingRefDto> missingRefs = null;
		List<int> missingConnections = null;
		if (opRefs == null)
		{
			refs = null;
			kinds = null;
			connections = null;
			return;
		}
		foreach (var opRef in opRefs)
		{
			if (opRef == null)
			{
				continue;
			}
			bool embeddedInPayload = false;
			int index = 0;
			// Ротация — часть идентичности сегмента (формат ключа «AssetId@X,Y,Z,Rotation» и
			// BuildCapture.FindByRef её различает): сегмент той же клетки с другим поворотом —
			// другой путь, он не закрывает зависимость этого connection (F13)
			while (embedded != null && index < embedded.Length)
			{
				var segment = embedded[index];
				if (segment != null
					&& segment.AssetId == opRef.AssetId
					&& segment.X == opRef.X
					&& segment.Y == opRef.Y
					&& segment.Z == opRef.Z
					&& segment.Rotation == opRef.Rotation)
				{
					embeddedInPayload = true;
					break;
				}
				index++;
			}
			if (!embeddedInPayload)
			{
				missingRefs ??= new List<BuildingRefDto>();
				missingConnections ??= new List<int>();
				missingRefs.Add(new BuildingRefDto
				{
					AssetId = opRef.AssetId,
					X = opRef.X,
					Y = opRef.Y,
					Z = opRef.Z,
					Rotation = opRef.Rotation
				});
				missingConnections.Add(opRef.ConnectionIndex);
			}
		}
		refs = (missingRefs != null && missingRefs.Count > 0) ? missingRefs.ToArray() : null;
		if (refs != null)
		{
			kinds = new DependencyRegistry.DepKind[refs.Length];
			for (int i = 0; i < kinds.Length; i++)
			{
				kinds[i] = DependencyRegistry.DepKind.TrackConnection;
			}
			connections = missingConnections.ToArray();
		}
		else
		{
			kinds = null;
			connections = null;
		}
	}
}
