using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Conveyors;
using VoxelTycoon.Tracks.Pipes;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;
// Соседние пути, которые игра перестроила при постройке здания: захват разницы и восстановление.
public static partial class BuildingExtraSync
{
	private static List<Track> CollectStationTracks(VehicleStation station)
	{
		var stationTracks = new List<Track>();
		var platforms = station.Platforms;
		if (platforms == null)
		{
			return stationTracks;
		}
		var platformList = platforms;
		foreach (var platform in platformList)
		{
			if ((platform?.Tracks) == null)
			{
				continue;
			}
			var tracks = platform.Tracks;
			foreach (var track in tracks)
			{
				if (track != null)
				{
					stationTracks.Add(track);
				}
			}
		}
		return stationTracks;
	}

	private static List<Track> CollectDepotTracks(VehicleDepot depot)
	{
		var tracks = new List<Track>();
		var spawnConnection = depot.SpawnConnection;
		var spawnTrack = spawnConnection?.Track;
		if (spawnTrack != null)
		{
			tracks.Add(spawnTrack);
		}
		var despawnConnection = depot.DespawnConnection;
		var despawnTrack = despawnConnection?.Track;
		if (despawnTrack != null)
		{
			tracks.Add(despawnTrack);
		}
		return tracks;
	}

	// Снимок «до» для соседского диффа (CaptureNeighborDiff): ключи всех бес-Parent
	// путей вокруг — дорог, рельсов, конвейеров
	public static HashSet<string> SnapshotTracksAround(Xyz position, int radius)
	{
		var trackKeys = new HashSet<string>();
		try
		{
			for (int i = -radius; i <= radius; i++)
			{
				for (int j = -radius; j <= radius; j++)
				{
					for (int k = -3; k <= 3; k++)
					{
						var buildingsHere =
							Manager<WorldManager>.Current.TakeBuildings(new Xyz(position.X + i, position.Y + k, position.Z + j));
						try
						{
							for (int l = 0; l < buildingsHere.Count; l++)
							{
								var building = buildingsHere[l];
								var track = building as Track;
								if (track != null && track.IsBuilt && track.Parent == null)
								{
									trackKeys.Add(RefKey(track));
								}
							}
						}
						finally
						{
							((IDisposable)buildingsHere)?.Dispose();
						}
					}
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SnapshotTracksAround failed: {ex.Message}");
		}
		return trackKeys;
	}

	private static string RefKey(Track track)
	{
		return $"{track.AssetId}:{track.Position.X},{track.Position.Y},{track.Position.Z} r{(int)track.Rotation} t{TrackShapeOf(track)}";
	}

	private static int TrackShapeOf(Building building)
	{
		var road = building as Road;
		if (road != null)
		{
			return (int)road.Type;
		}
		var rail = building as Rail;
		if (rail != null)
		{
			return (int)rail.Type;
		}
		return building switch
		{
			Conveyor conveyor => (int)conveyor.Type,
			Pipe pipe => (int)pipe.Type,
			_ => 0
		};
	}

	private static bool IsSameShape(Building existing, TrackSegmentDto segment)
	{
		if (existing == null)
		{
			return false;
		}
		// WithEmbankment — свойство Rail/Road (не базового Track/Building)
		if (TrackShapeOf(existing) != segment.TrackType)
		{
			return false;
		}
		var road = existing as Road;
		if (road != null && road.WithEmbankment != segment.WithEmbankment)
		{
			return false;
		}
		var rail = existing as Rail;
		if (rail != null && (int)rail.ElectrificationMode != segment.Electrification)
		{
			// электрификация различается — не «та же форма», рассинхрон исправится пересборкой.
			// Сравнение симметричное (как SegmentMatches): пропуск при Electrification==0
			// матчил НЕ-электрифицированный сегмент с любой электрификацией стоящего рельса
			return false;
		}
		// флип пути — часть формы: платформа с обратным направлением
		// пути считалась «той же» и не пересобиралась (SegmentMatches флип уже проверял)
		var track = existing as Track;
		if (track != null && segment.Flipped != null)
		{
			try
			{
				int pc = track.PathCount;
				for (int i = 0; i < pc && i < segment.Flipped.Length; i++)
				{
					var path = track.GetPath(i);
					if (path != null && path.IsFlipped != segment.Flipped[i])
					{
						return false;
					}
				}
			}
			catch (Exception exFlip)
			{
				MpLog.Dbg($"IsSameShape flip: {exFlip.Message}");
			}
		}
		return true;
	}

	public static void CaptureNeighborDiff(BuildingExtraDto dto, Xyz position, HashSet<string> before, int radius = 10)
	{
		if (dto == null || before == null)
		{
			return;
		}
		try
		{
			var changed = new List<Track>();
			for (int i = -radius; i <= radius; i++)
			{
				for (int j = -radius; j <= radius; j++)
				{
					for (int k = -3; k <= 3; k++)
					{
						var buildingsHere =
							Manager<WorldManager>.Current.TakeBuildings(new Xyz(position.X + i, position.Y + k, position.Z + j));
						try
						{
							for (int l = 0; l < buildingsHere.Count; l++)
							{
								var building = buildingsHere[l];
								var track = building as Track;
								if (track != null
									&& track.IsBuilt
									&& track.Parent == null
									&& !before.Contains(RefKey(track))
									&& !changed.Contains(track))
								{
									changed.Add(track);
								}
							}
						}
						finally
						{
							((IDisposable)buildingsHere)?.Dispose();
						}
					}
				}
			}
			// Снимок «до»/«после» и так ограничивает diff изменениями этой постройки, а
			// заявленный dto.EmbeddedTrackKind на эхо-пути хоста приходит от клиента
			// (перезаписывается до захвата) — неверный kind оставлял diff пустым и
			// соседи не восстанавливались у клиентов до зонной сверки. Вид берём по
			// факту: однородный diff и есть соседство; смешанный срезаем по заявке,
			// как раньше (NeighborTracks строятся одним видом целиком)
			if (changed.Count > 0)
			{
				bool homogeneous = true;
				var firstKind = KindOf(changed[0]);
				for (int i = 1; i < changed.Count; i++)
				{
					if (KindOf(changed[i]) != firstKind)
					{
						homogeneous = false;
						break;
					}
				}
				var selected = changed;
				if (!homogeneous)
				{
					selected = changed.Where(track => KindOf(track) == dto.EmbeddedTrackKind).ToList();
				}
				if (selected.Count > 0)
				{
					dto.NeighborTracks = ConvertToSegmentDtos(selected);
					dto.NeighborTrackKind = KindOf(selected[0]);
					string changedCount = selected.Count.ToString();
					var xyz = position;
					MpLog.Info($"CaptureNeighborDiff: {changedCount} neighbor track(s) changed around {xyz}");
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"CaptureNeighborDiff failed: {ex.Message}");
		}
	}

	private static TrackKind KindOf(Track track)
	{
		if (track is Road)
		{
			return TrackKind.Road;
		}
		if (track is Rail)
		{
			return TrackKind.Rail;
		}
		if (track is Conveyor)
		{
			return TrackKind.Conveyor;
		}
		return TrackKind.Pipe;
	}

	// геометрический предел клиентских авто-путей: встроенные — у
	// габарита здания (платформы выступают), соседние — рядом со зданием. Всё
	// дальнее и сверхлимитное не строится и не трогается: «бесплатные пути через
	// всю карту» и снос чужих кусков вне зоны стройки закрыты.
	// Здание применяется до Place: его Position ещё нулевой, и «зона здания» уезжала в начало
	// координат — встроенные пути любого здания дальше margin от (0,0) объявлялись
	// «вне зоны», депо не находило свой путь выезда и откатывалось (CLIENT BUILD FAILED).
	// Вызывающий задаёт будущую позицию на время применения.
	[ThreadStatic]
	private static bool _hasPlacementAnchor;

	[ThreadStatic]
	private static Xyz _placementAnchor;

	internal static void SetPlacementAnchor(Xyz anchor)
	{
		_placementAnchor = anchor;
		_hasPlacementAnchor = true;
	}

	internal static void ClearPlacementAnchor()
	{
		_hasPlacementAnchor = false;
	}

	private static bool RefNearFootprint(Building building, int x, int z, int margin)
	{
		if (building == null)
		{
			return false;
		}
		try
		{
			var position = _hasPlacementAnchor ? _placementAnchor : building.Position;
			var size = building.Size;
			int maxX = position.X + Math.Max(1, size.X) - 1;
			int maxZ = position.Z + Math.Max(1, size.Z) - 1;
			return x >= position.X - margin && x <= maxX + margin && z >= position.Z - margin && z <= maxZ + margin;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"BuildingExtraSync.RefNearFootprint: {ex.Message}");
			return false;
		}
	}

	/// <summary>Чужой ли существующий кусок для замены (separate): снимать нельзя.</summary>
	private static bool OwnedByOtherCompany(Building existing, Building owner)
	{
		try
		{
			return existing != null
				&& owner != null
				&& existing.Company != null
				&& owner.Company != null
				&& existing.Company != owner.Company;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("BuildingExtraSync.OwnedByOtherCompany", swallowed);
			return false;
		}
	}

	// Повтор журнала после сбоя применяет и подтверждения самого хоста: в них соседи настоящие
	private static bool IsGuestClaim(bool confirmedByHost)
	{
		return ModEntry.HostApplySide && !(ModEntry.ReplayingJournal && confirmedByHost);
	}

	public static void EnsureNeighborTracksBuilt(Building building, BuildingExtraDto extra, bool confirmedByHost)
	{
		if (extra?.NeighborTracks == null || extra.NeighborTracks.Length == 0)
		{
			return;
		}
		// На стороне применения намерения (хост/реплей) Extra пришёл от клиента:
		// легитимный клиент NeighborTracks не заполняет никогда (поле пишет только
		// хвостовой захват в подтверждении), а стройка по нему шла бесплатно
		// (charge:false) — повторными билдами неограниченная бесплатная сеть.
		// Соседей хост строит сам как побочный эффект постройки и рассылает свой diff.
		if (IsGuestClaim(confirmedByHost))
		{
			MpLog.Error(
				$"EnsureNeighborTracksBuilt: клиентские NeighborTracks ({extra.NeighborTracks.Length}) на стороне хоста игнорируются");
			return;
		}
		var toBuild = new List<TrackSegmentDto>();
		var neighborTracks = extra.NeighborTracks;
		// Кап здесь — только анти-фриз (каждый кусок — линейный скан зданий FindByRef),
		// а не предел игры: легитимный дифф хоста ничем не ограничен, рельсовая станция
		// перестраивает соседей до MaxLength=50 на каждом пути (RailStationSharedData), и обрезанный
		// дифф оставлял клиентов без кусков до зонной сверки
		if (neighborTracks.Length > CommandPayloadLimits.MaxTracksPerBuild)
		{
			MpLog.Error($"EnsureNeighborTracksBuilt: NeighborTracks {neighborTracks.Length} — обрезано (подозрительная заявка)");
			Array.Resize(ref neighborTracks, CommandPayloadLimits.MaxTracksPerBuild);
		}
		bool suppressSend = DemolitionSync.SuppressSend;
		DemolitionSync.SuppressSend = true;
		try
		{
			var neighbors = neighborTracks;
			foreach (var neighbor in neighbors)
			{
				if (!RefNearFootprint(building, neighbor.X, neighbor.Z, 32))
				{
					MpLog.Error($"EnsureNeighborTracksBuilt: ref вне зоны здания — пропущен @{neighbor.X},{neighbor.Z}");
					continue;
				}
				var standing = TrackSync.FindSegment(neighbor);
				if (standing == null)
				{
					toBuild.Add(neighbor);
				}
				else if (!IsSameShape(standing, neighbor))
				{
					if (OwnedByOtherCompany(standing, building))
					{
						MpLog.Error($"EnsureNeighborTracksBuilt: чужой кусок не заменяется @{neighbor.X},{neighbor.Z}");
						continue;
					}
					// парентленный кусок (встроенный путь депо/станции) не сносим: FindByRef
					// перебирает все здания без Parent-фильтра, а снос парентленного куска
					// валит его родителя (что TrackSync.RemoveSegments явно запрещает)
					if (standing.Parent != null)
					{
						MpLog.Error($"EnsureNeighborTracksBuilt: парентленный кусок не заменяется @{neighbor.X},{neighbor.Z}");
						continue;
					}
					MpLog.Info(
						$"EnsureNeighborTracksBuilt: replacing wrong-shape piece at {neighbor.X},{neighbor.Y},{neighbor.Z} (has "
							+ $"t{TrackShapeOf(standing)}, need t{neighbor.TrackType})");
					try
					{
						standing.Remove(true);
					}
					catch (Exception ex)
					{
						MpLog.Error($"shape replace remove failed: {ex.Message}");
					}
					toBuild.Add(neighbor);
				}
				else
				{
					// совпал по форме: CityRef/RebuildMode не входят в IsSameShape — догоняем
					// у стоящего куска (как keep-путь BuildSegmentsInner), иначе кусок без
					// города сверка зон считает лишним и сносит. RebuildMode — в обе стороны:
					// Default(0) тоже применяется, иначе застывший на клиенте Handle/Immutable
					// не снимался заявкой Default
					if (standing is Track standingTrack
						&& (int)standingTrack.RebuildMode != neighbor.RebuildMode)
					{
						standingTrack.RebuildMode = (RebuildMode)neighbor.RebuildMode;
					}
					if (neighbor.CityRef != 0 && standing.City == null)
					{
						ApplyCityRef(standing, neighbor.CityRef);
					}
				}
			}
		}
		finally
		{
			DemolitionSync.SuppressSend = suppressSend;
		}
		if (toBuild.Count <= 0)
		{
			return;
		}
		var sb = new StringBuilder();
		for (int i = 0; i < toBuild.Count; i++)
		{
			if (i > 0)
			{
				sb.Append(", ");
			}
			sb.Append(toBuild[i].AssetId).Append("@").Append(toBuild[i].X)
				.Append(",")
				.Append(toBuild[i].Y)
				.Append(",")
				.Append(toBuild[i].Z)
				.Append(" r")
				.Append(toBuild[i].Rotation);
		}
		MpLog.Info($"EnsureNeighborTracksBuilt: building {toBuild.Count} neighbor track(s) for {building?.GetType().Name}: {sb}");
		TrackSync.BuildSegments(toBuild.ToArray(), extra.NeighborTrackKind, building.OrNull()?.Company, charge: false);
	}

	// аналог TrackSync.ApplyCityRef (тот приватен): CityRef — номер города хоста + 1
	private static void ApplyCityRef(Building building, int cityRef)
	{
		if (building == null || cityRef == 0)
		{
			return;
		}
		try
		{
			var city = CityIdMap.Find(cityRef - 1);
			if (city != null)
			{
				SetCity(building, city);
			}
			else
			{
				MpLog.Info($"BuildingExtraSync.ApplyCityRef: города {cityRef - 1} нет — кусок остаётся без привязки");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"BuildingExtraSync.ApplyCityRef: кусок @ {building.Position} не привязан к городу {cityRef - 1}: {ex.Message}");
		}
	}
}
