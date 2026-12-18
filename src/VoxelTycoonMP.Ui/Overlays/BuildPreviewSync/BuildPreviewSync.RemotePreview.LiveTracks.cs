using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoon.Tracks.Pipes;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Превью чужих путей так же, как свой призрак рисует сама игра (TrackBuilderTool): настоящий кусок
// из пула менеджера (Take), поставленный на место без постройки (Place) и окрашенный (SetTint).
// Раньше это были плоские плитки — «дорога выглядит плохо». Куски переиспользуются между сообщениями:
// при новом плане меняется только то, что поменялось (без пересоздания до 400 объектов = лаг).
public partial class BuildPreviewSync
{
	private sealed partial class RemotePreview
	{
		private sealed class LiveTrack
		{
			public Track Track;
			public TrackKind Kind;
			public int AssetId;
			public int Rotation;
			public int TrackType;
			public bool WithEmbankment;
			public int X;
			public int Y;
			public int Z;
		}

		private readonly List<LiveTrack> _liveTracks = new();

		private Color _liveTint;

		// true — все куски плана показаны настоящими моделями; false — откат на плоские плитки
		private bool SyncLiveTracks(TrackSegmentDto[] segments, TrackKind kind, Color tint)
		{
			if (segments == null || segments.Length == 0)
			{
				ReleaseLiveTracks();
				return false;
			}
			bool tintChanged = tint != _liveTint;
			_liveTint = tint;
			for (int i = 0; i < segments.Length; i++)
			{
				var seg = segments[i];
				if (seg == null)
				{
					ReleaseLiveTracks();
					return false;
				}
				var live = i < _liveTracks.Count ? _liveTracks[i] : null;
				if (!SameModel(live, kind, seg))
				{
					if (live != null)
					{
						ReleaseOne(live);
					}
					var track = TakeTrack(kind, seg);
					if (track == null)
					{
						if (live != null)
						{
							_liveTracks.RemoveAt(i);
						}
						ReleaseLiveTracks();
						return false;
					}
					live = new LiveTrack
					{
						Track = track,
						Kind = kind,
						AssetId = seg.AssetId,
						Rotation = seg.Rotation,
						TrackType = seg.TrackType,
						WithEmbankment = seg.WithEmbankment,
						X = int.MinValue
					};
					if (i < _liveTracks.Count)
					{
						_liveTracks[i] = live;
					}
					else
					{
						_liveTracks.Add(live);
					}
					live.Track.SetTint(tint);
				}
				else if (tintChanged)
				{
					live.Track.SetTint(tint);
				}
				if (live.X != seg.X || live.Y != seg.Y || live.Z != seg.Z)
				{
					live.Track.Place(new Xyz(seg.X, seg.Y, seg.Z));
					live.X = seg.X;
					live.Y = seg.Y;
					live.Z = seg.Z;
				}
			}
			// лишние куски от прошлого (более длинного) плана — обратно в пул игры
			for (int i = _liveTracks.Count - 1; i >= segments.Length; i--)
			{
				ReleaseOne(_liveTracks[i]);
				_liveTracks.RemoveAt(i);
			}
			return true;
		}

		// тот же ассет/поворот/тип/насыпь — кусок можно просто передвинуть, без замены модели
		private static bool SameModel(LiveTrack live, TrackKind kind, TrackSegmentDto seg)
		{
			if (live == null || live.Track == null || live.Kind != kind || live.AssetId != seg.AssetId)
			{
				return false;
			}
			return live.Rotation == seg.Rotation && live.TrackType == seg.TrackType && live.WithEmbankment == seg.WithEmbankment;
		}

		private static Track TakeTrack(TrackKind kind, TrackSegmentDto seg)
		{
			try
			{
				var rotation = (BuildingRotation)seg.Rotation;
				switch (kind)
				{
					case TrackKind.Road:
						return LazyManager<RoadManager>.Current.Take(seg.AssetId, rotation, (RoadType)seg.TrackType, seg.WithEmbankment);
					case TrackKind.Rail:
						return LazyManager<RailManager>.Current.Take(seg.AssetId, rotation, (RailType)seg.TrackType, seg.WithEmbankment);
					case TrackKind.Conveyor:
						return LazyManager<ConveyorManager>.Current.Take(seg.AssetId, rotation, (ConveyorType)seg.TrackType, seg.WithEmbankment);
					case TrackKind.Pipe:
						return LazyManager<PipeManager>.Current.Take(seg.AssetId, rotation, (PipeType)seg.TrackType, seg.WithEmbankment);
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"RemotePreview.TakeTrack({kind} asset={seg.AssetId}): {ex.Message}");
			}
			return null;
		}

		private static void ReleaseOne(LiveTrack live)
		{
			if (live == null)
			{
				return;
			}
			var track = live.Track;
			live.Track = null;
			// уничтоженный объект (смена мира) — в пул не возвращаем
			if (track == null || track.IsBuilt)
			{
				return;
			}
			try
			{
				track.SetTint(null);
				switch (track)
				{
					case Road road:
						LazyManager<RoadManager>.Current.Release(road);
						break;
					case Rail rail:
						LazyManager<RailManager>.Current.Release(rail);
						break;
					case Conveyor conveyor:
						LazyManager<ConveyorManager>.Current.Release(conveyor);
						break;
					case Pipe pipe:
						LazyManager<PipeManager>.Current.Release(pipe);
						break;
					default:
						UnityEngine.Object.Destroy(track.gameObject);
						break;
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"RemotePreview.ReleaseOne: {ex.Message}");
			}
		}

		private void ReleaseLiveTracks()
		{
			for (int i = 0; i < _liveTracks.Count; i++)
			{
				ReleaseOne(_liveTracks[i]);
			}
			_liveTracks.Clear();
		}
	}
}
