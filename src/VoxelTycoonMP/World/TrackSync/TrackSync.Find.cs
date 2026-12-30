using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;
// Поиск стоящих кусков по сегментам сообщения. Рельсы игра разрешает класть поверх рельсов: прямой и
// поворот на развязке стоят в одной клетке с одним поворотом, и ссылка без вида куска находит любой из них.
public static partial class TrackSync
{
	/// <summary>Стоящие куски, порядок — как у сегментов. null — такого куска в мире нет, даже если
	/// в его клетке лежит рельс другого вида.</summary>
	internal static Building[] FindSegments(IList<TrackSegmentDto> segments)
	{
		var found = BuildCapture.FindByRefs(RefsOfSegments(segments));
		for (int i = 0; i < found.Length; i++)
		{
			found[i] = OfSameLine(found[i], segments[i]);
		}
		return found;
	}

	internal static Building FindSegment(TrackSegmentDto segment)
	{
		return OfSameLine(BuildCapture.FindByRef(RefOfSegment(segment)), segment);
	}

	private static Building OfSameLine(Building found, TrackSegmentDto segment)
	{
		if (segment == null || found == null || !(found is Rail rail) || SameLine(rail.Type, (RailType)segment.TrackType))
		{
			return found;
		}
		var rotation = (BuildingRotation)segment.Rotation;
		Building reversed = null;
		foreach (var other in SameAnchor(rail))
		{
			if (!(other is Rail candidate) || !other.IsBuilt || !SameLine(candidate.Type, (RailType)segment.TrackType))
			{
				continue;
			}
			if (other.Rotation == rotation)
			{
				return other;
			}
			if (IsReversible(candidate.Type) && other.Rotation == rotation.Add(BuildingRotation.Rotate180))
			{
				reversed = other;
			}
		}
		return reversed ?? (CanOverlap(rail.Type) && CanOverlap((RailType)segment.TrackType) ? null : found);
	}

	// Рельсы того же актива с тем же углом. По клеткам мира их не найти: поворот свою угловую клетку не занимает
	private static IEnumerable<Building> SameAnchor(Rail rail)
	{
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < buildings.Count; i++)
		{
			if (buildings[i] != null && buildings[i].AssetId == rail.AssetId && buildings[i].Position == rail.Position)
			{
				yield return buildings[i];
			}
		}
	}

	// Обрубок и целый кусок — одна и та же колея: второй заменяет первый, а не ложится поверх
	private static bool SameLine(RailType first, RailType second)
	{
		return WithoutCap(first) == WithoutCap(second);
	}

	private static RailType WithoutCap(RailType type)
	{
		return type switch
		{
			RailType.StraightCap => RailType.Straight,
			RailType.DiagonalCap => RailType.Diagonal,
			_ => type
		};
	}

	// прямой кусок, повёрнутый на 180°, — тот же кусок
	private static bool IsReversible(RailType type)
	{
		return type == RailType.Straight || type == RailType.Diagonal;
	}

	// Новый рельс и стоящий занимают общие клетки. Поворот и подъём занимают не весь свой прямоугольник,
	// а соседним кускам одной линии игра делить клетки разрешает, когда они сходятся концами
	// (TrackBuilderTool.CanBuild, RailBuilderTool.CanBuildOver)
	private static bool LiesAcross(TrackSegmentDto segment, Rail standing)
	{
		var piece = (Track)TakePiece(TrackKind.Rail, segment);
		try
		{
			using var cells = piece.TakeXyzPositions();
			using var taken = standing.TakeXyzPositions();
			return taken.Exists(cells.Contains)
				&& !piece.Joints.Exists(joint => joint.Connectable && standing.Joints.Exists(other => other.Connectable
					&& joint.IsOpposite(other) && Vector3.Distance(joint.Position, other.Position) < 0.1f));
		}
		finally
		{
			piece.Remove(true);
		}
	}

	private static IReadOnlyList<Building> BuildingsAt(Xyz position)
	{
		object atCell = Manager<WorldManager>.Current.GetBuildings(position);
		return atCell is Building single ? new[] { single } : atCell as List<Building> ?? (IReadOnlyList<Building>)Array.Empty<Building>();
	}
}
