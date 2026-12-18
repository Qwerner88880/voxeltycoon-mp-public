using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools.Builder;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Roads;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;
// Пути, встроенные в здание (рельсы станции, дорога депо): захват и восстановление.
public static partial class BuildingExtraSync
{
	private static void CaptureEmbeddedTracks(List<Track> tracks, BuildingExtraDto dto)
	{
		if (tracks == null || tracks.Count == 0)
		{
			return;
		}
		var seenKeys = new HashSet<string>();
		var segments = new List<TrackSegmentDto>();
		TrackKind? trackKind = null;
		foreach (var track in tracks)
		{
			if (track == null)
			{
				continue;
			}
			string trackKey = $"{track.AssetId}_{track.Position.X}_{track.Position.Y}_{track.Position.Z}";
			if (!seenKeys.Add(trackKey))
			{
				continue;
			}
			var segment = new TrackSegmentDto
			{
				AssetId = track.AssetId,
				X = track.Position.X,
				Y = track.Position.Y,
				Z = track.Position.Z,
				Rotation = (int)track.Rotation,
				RebuildMode = (int)track.RebuildMode,
				CityRef = TrackSync.CityRefOf(track)
			};
			var road = track as Road;
			TrackKind kindOfTrack;
			if (road != null)
			{
				kindOfTrack = TrackKind.Road;
				segment.TrackType = (int)road.Type;
				segment.WithEmbankment = road.WithEmbankment;
			}
			else
			{
				var rail = track as Rail;
				if (rail == null)
				{
					continue;
				}
				kindOfTrack = TrackKind.Rail;
				segment.TrackType = (int)rail.Type;
				segment.WithEmbankment = rail.WithEmbankment;
				segment.Electrification = (int)rail.ElectrificationMode;
			}
			if (trackKind.HasValue && trackKind.Value != kindOfTrack)
			{
				MpLog.Error("CaptureEmbeddedTracks: mixed track kinds on one building, skipping mismatched segment");
				continue;
			}
			trackKind = kindOfTrack;
			try
			{
				if (track.PathCount > 0)
				{
					bool[] flipped = new bool[track.PathCount];
					for (int i = 0; i < flipped.Length; i++)
					{
						flipped[i] = track.GetPath(i).IsFlipped;
					}
					segment.Flipped = flipped;
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"BuildingExtraSync.CaptureEmbeddedTracks failed: {ex.Message}");
			}
			segments.Add(segment);
		}
		if (segments.Count != 0)
		{
			dto.EmbeddedTracks = segments.ToArray();
			dto.EmbeddedTrackKind = trackKind.GetValueOrDefault();
		}
	}

	public static void CaptureFromTool(BuilderTool tool, BuildingExtraDto dto)
	{
		if (tool == null || dto == null)
		{
			return;
		}
		try
		{
			List<Track> built;
			if (tool is VehicleStationBuilderTool && StationGetRecipesMethod != null && StationGetTrackMethod != null)
			{
				built = CollectFromRecipe(tool, StationGetRecipesMethod, StationGetTrackMethod);
			}
			else
			{
				if (tool is not VehicleDepotBuilderTool || DepotGetRecipesMethod == null || DepotGetTrackMethod == null)
				{
					return;
				}
				built = CollectFromRecipe(tool, DepotGetRecipesMethod, DepotGetTrackMethod);
			}
			if (built.Count > 0)
			{
				CaptureEmbeddedTracks(built, dto);
			}
			var removed = CollectHandlerRemovedTracks(tool);
			if (removed.Count > 0)
			{
				dto.RemovedEmbeddedTracks = ConvertToSegmentDtos(removed);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"CaptureFromTool failed: {ex.Message}");
		}
	}

	// Полный снимок куска (тип, насыпь, электрификация И развороты путей) — тот же, что у
	// обычной стройки пути. Раньше развороты писались только у рельсов: дорожные куски вокруг
	// депо (соседи и встроенные) собирались у получателя с путями по умолчанию, и стык с
	// депо/дорогой не совпадал по направлению — дорога «не соединялась».
	private static TrackSegmentDto[] ConvertToSegmentDtos(List<Track> tracks)
	{
		var segments = new List<TrackSegmentDto>();
		foreach (var track in tracks)
		{
			if (track == null)
			{
				continue;
			}
			try
			{
				var segment = TrackSync.SegmentDtoOf(track);
				if (segment != null)
				{
					segments.Add(segment);
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"BuildingExtraSync.ConvertToSegmentDtos failed: {ex.Message}");
			}
		}
		return segments.ToArray();
	}

	private static List<Track> CollectFromRecipe(object tool, MethodInfo getRecipes, MethodInfo getTrack)
	{
		var tracks = CollectHandlerTracks(tool);
		if (tracks.Count > 0)
		{
			return tracks;
		}
		if (getRecipes.Invoke(tool, null) is not IEnumerable recipes)
		{
			return tracks;
		}
		foreach (object recipe in recipes)
		{
			if (recipe != null)
			{
				object trackObj = getTrack.Invoke(tool, new object[] { recipe });
				var track = trackObj as Track;
				if (track != null)
				{
					tracks.Add(track);
				}
			}
		}
		return tracks;
	}

	private static void ProcessRemovedEmbeddedTracks(Building building, BuildingExtraDto extra)
	{
		bool suppressSend = DemolitionSync.SuppressSend;
		DemolitionSync.SuppressSend = true;
		try
		{
			var refs = CollectRemovalRefs(building, extra);
			var found = BuildCapture.FindByRefs(refs);
			DropResolvedPieces(found, refs);
		}
		finally
		{
			DemolitionSync.SuppressSend = suppressSend;
		}
	}

	// Рефы на снос из заявки: null-элемент и элемент вне зоны здания пропускаются
	// (null валил применение NRE ещё до FindByRefs — эхо хоста несло бы сбой всем
	// клиентам; без зонного фильтра crafted-клиент сносил бы произвольный трек в
	// любой точке мира — право Demolish снос по Extra не проходит). Легитимный
	// продюсер — _tracksToRemove тулзы: игра кладёт туда куски, стоящие ровно на
	// местах будущих встроенных путей рецепта (GetAlreadyBuilt в PlaceGhost)
	private static BuildingRefDto[] CollectRemovalRefs(Building building, BuildingExtraDto extra)
	{
		var refs = new BuildingRefDto[extra.RemovedEmbeddedTracks.Length];
		for (int i = 0; i < refs.Length; i++)
		{
			// null-элемент (Newtonsoft допускает) раньше валил применение NRE ещё до FindByRefs:
			// EnsureEmbeddedTracksBuilt без catch, исключение глотается в Apply уже ПОСЛЕ всего
			// остального Extra — станция без платформ, депо без коннектов (эхо хоста несёт те
			// же null всем клиентам). Дыру оставляем: FindByRefs null-рефы пропускает,
			// а guard found[i] != null ниже — тоже (как в TrackSync.RemoveSegments)
			if (extra.RemovedEmbeddedTracks[i] == null)
			{
				MpLog.Error($"RemovedEmbeddedTracks: [{i}] == null — пропущено (подозрительная заявка)");
				continue;
			}
			// снос — та же география, что и постройка встроенных путей (запас 24): без зоны
			// crafted-клиент сносил произвольный трек в любой точке мира — ownership-барьер
			// BuildObstaclesAllowed в coop пропускает любой объект (та же дыра, что у
			// Obstacles до ObstaclesInsideFootprint), а право Demolish снос по Extra не
			// проходит. Легитимный продюсер — _tracksToRemove тулзы: игра кладёт туда
			// куски, стоящие ровно на местах будущих встроенных путей рецепта
			// (GetAlreadyBuilt в PlaceGhost), — те же позиции, что у EmbeddedTracks
			if (!RefNearFootprint(building, extra.RemovedEmbeddedTracks[i].X, extra.RemovedEmbeddedTracks[i].Z, 24))
			{
				MpLog.Error(
					$"RemovedEmbeddedTracks: [{i}] вне зоны здания — пропущено @{extra.RemovedEmbeddedTracks[i].X},{extra.RemovedEmbeddedTracks[i].Z}");
				continue;
			}
			refs[i] = new BuildingRefDto
			{
				AssetId = extra.RemovedEmbeddedTracks[i].AssetId,
				X = extra.RemovedEmbeddedTracks[i].X,
				Y = extra.RemovedEmbeddedTracks[i].Y,
				Z = extra.RemovedEmbeddedTracks[i].Z,
				Rotation = extra.RemovedEmbeddedTracks[i].Rotation
			};
		}
		return refs;
	}

	// Снос резолвнутых кусков (батч-резолв: один FindByRefs вместо N одиночных
	// FindByRef): парентленный кусок не сносим — снос валит его родителя; после
	// Remove — пост-проверка полноты и адресный ресинк при сбое
	private static void DropResolvedPieces(Building[] found, BuildingRefDto[] refs)
	{
		for (int i = 0; i < found.Length; i++)  // батч-резолв: один FindByRefs вместо N одиночных FindByRef
		{
			try
			{
				if (found[i] != null)
				{
					// парентленный кусок не сносим: снос валит его родителя (guard как в
					// TrackSync.RemoveSegments/BuildCapture.ApplyObstacles). Легитимный
					// продюсер поля — _tracksToRemove тулзы, а игра кладёт туда только
					// бес-Parent'а или RebuildMode.Handle (GetAlreadyBuilt)
					var parentedPiece = found[i] as Track;
					if (found[i].Parent != null
						&& (parentedPiece == null || parentedPiece.RebuildMode != RebuildMode.Handle))
					{
						MpLog.Error(
							$"RemovedEmbeddedTracks: парентленный кусок не сносится {refs[i].AssetId}@{refs[i].X},{refs[i].Y},{refs[i].Z}");
						continue;
					}
					NoteRemovedPiece(found[i]);
					found[i].Remove(true);
					// Remove без исключения ещё не значит «снесён до конца»: тихий
					// неполный снос оставлял постоянное расхождение миров (пост-проверка
					// та же, что в BuildCapture.ApplyObstacles)
					if (!BuildCapture.IsRemovalComplete(found[i]))
					{
						MpLog.Error(
							$"RemovedEmbeddedTracks: снос {refs[i].AssetId}@{refs[i].X},{refs[i].Y},{refs[i].Z} неполный "
								+ $"(built={found[i].IsBuilt} destroyed={found[i].IsDestroyed})");
						ModEntry.RequestBuildingResync(refs[i], "embedded removal incomplete");
					}
				}
			}
			catch (Exception exRemove)
			{
				// снос не удался: строить поверх нельзя — запросим ресинк здания
				MpLog.Error(
					$"RemovedEmbeddedTracks: снос {refs[i].AssetId}@{refs[i].X},{refs[i].Y},{refs[i].Z} failed: {exRemove.Message}");
				ModEntry.RequestBuildingResync(refs[i], "embedded removal failed");
			}
		}
	}

	// Снос куска при стройке записывается в журнал ДО удаления: откат неудачной постройки
	// возвращал здание и построенные куски, а снесённые оставались потерянными — у хоста
	// в линии не хватало куска, у гостей он был. Тот же снимок, что у TrackSync.RemoveSegments.
	// Вне открытой операции журнал закрыт, и запись ничего не делает
	private static void NoteRemovedPiece(Building piece)
	{
		if (piece is Track track)
		{
			var segment = TrackSync.SegmentDtoOf(track);
			MutationJournal.NoteRemovedTrack(segment, segment.TrackKindForRebuild,
				(byte)(track.Company != null ? track.Company.Id : 0));
		}
	}

	private static void EnsureEmbeddedTracksBuilt(Building building, BuildingExtraDto extra)
	{
		try
		{
			// RemovedEmbeddedTracks обрабатывается ДО гварда EmbeddedTracks: тул мог
			// снести старые встроенные пути, не построив новых (перестановка здания) —
			// ранний return оставлял старые навсегда
			if (extra?.RemovedEmbeddedTracks != null && extra.RemovedEmbeddedTracks.Length != 0)
			{
				ProcessRemovedEmbeddedTracks(building, extra);
			}
			if (extra?.EmbeddedTracks == null || extra.EmbeddedTracks.Length == 0)
			{
				return;
			}
			List<TrackSegmentDto> toBuild = null;
			var embeddedTracks = extra.EmbeddedTracks;
			if (embeddedTracks.Length > 64)
			{
				MpLog.Error($"EnsureEmbeddedTracksBuilt: EmbeddedTracks {embeddedTracks.Length} > 64 — обрезано (подозрительная заявка)");
				Array.Resize(ref embeddedTracks, 64);
			}
			foreach (var embedded in embeddedTracks)
			{
				// Заявка допускается только в пределах того, что рецепт здания строит сам
				// (SetExpectedEmbedded фиксирует рефы детей-путей до их Drop'а): легитимный
				// продюсер (CaptureFromTool) заявляет ровно детей рецепта, всё сверх —
				// придуманные куски, не покрытые ценой постройки. Фильтр работает на КАЖДОЙ
				// применяющей стороне, а не только на HostApplySide: набор вычисляется из
				// того же рецепта и якоря сообщения, а эхо необрезанной заявки в
				// BuildConfirmed иначе строило у клиентов куски, отброшенные хостом, —
				// миры расходились до зонной сверки
				if (_expectedEmbeddedKeys != null
					&& !_expectedEmbeddedKeys.Contains(EmbeddedKey(embedded)))
				{
					MpLog.Error(
						$"EnsureEmbeddedTracksBuilt: заявка вне набора рецепта — пропущена @{embedded.X},{embedded.Y},{embedded.Z}");
					continue;
				}
				// встроенные пути — только у габарита здания (платформы
				// выступают — запас 24): клиентский список раньше строил что угодно бесплатно
				if (!RefNearFootprint(building, embedded.X, embedded.Z, 24))
				{
					MpLog.Error($"EnsureEmbeddedTracksBuilt: ref вне зоны здания — пропущен @{embedded.X},{embedded.Z}");
					continue;
				}
				var standing = BuildCapture.FindByRef(new BuildingRefDto
				{
					AssetId = embedded.AssetId,
					X = embedded.X,
					Y = embedded.Y,
					Z = embedded.Z,
					Rotation = embedded.Rotation
				});
				if (standing != null && IsSameShape(standing, embedded))
				{
					continue;
				}
				if (standing != null)
				{
					if (OwnedByOtherCompany(standing, building))
					{
						MpLog.Error($"EnsureEmbeddedTracksBuilt: чужой кусок не заменяется @{embedded.X},{embedded.Z}");
						continue;
					}
					// парентленный кусок (встроенный путь депо/станции) не сносим: FindByRef
					// перебирает все здания без Parent-фильтра, а снос парентленного куска
					// валит его родителя — тот же guard, что в EnsureNeighborTracksBuilt,
					// TrackSync.RemoveSegments и BuildCapture.ApplyObstacles
					if (standing.Parent != null)
					{
						MpLog.Error($"EnsureEmbeddedTracksBuilt: парентленный кусок не заменяется @{embedded.X},{embedded.Z}");
						continue;
					}
					MpLog.Info($"EnsureEmbeddedTracksBuilt: replacing wrong-shape piece at {embedded.X},{embedded.Y},{embedded.Z}");
					bool suppressSend = DemolitionSync.SuppressSend;
					DemolitionSync.SuppressSend = true;
					NoteRemovedPiece(standing);
					try
					{
						standing.Remove(true);
					}
					catch (Exception ex)
					{
						MpLog.Dbg($"BuildingExtraSync.EnsureEmbeddedTracksBuilt: existing.Remove failed: {ex.Message}");
					}
					finally
					{
						DemolitionSync.SuppressSend = suppressSend;
					}
				}
				toBuild ??= new List<TrackSegmentDto>();
				toBuild.Add(embedded);
			}
			if (toBuild == null || toBuild.Count == 0)
			{
				MpLog.Info(
					$"EnsureEmbeddedTracksBuilt: nothing to build (embedded={extra.EmbeddedTracks.Length}, "
						+ $"removed={extra.RemovedEmbeddedTracks?.Length ?? 0})");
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
			MpLog.Info($"EnsureEmbeddedTracksBuilt: building {toBuild.Count} embedded track(s) for {building?.GetType().Name}: {sb}");
			TrackSync.BuildSegments(toBuild.ToArray(), extra.EmbeddedTrackKind, building.OrNull()?.Company, charge: false);
			// Построенные куски парентим к зданию: игра на хосте держит embedded-детей
			// детьми (Parent), и WorldZones.IsTracked по этому признаку исключает их
			// из сверки с обеих сторон одинаково. Без парента гость держал их
			// самостоятельными tracked-зданиями (Δ1 и лишние концы, city1 20261211).
			if (building != null)
			{
				foreach (var seg in toBuild)
				{
					var built = BuildCapture.FindByRef(new BuildingRefDto
					{
						AssetId = seg.AssetId,
						X = seg.X,
						Y = seg.Y,
						Z = seg.Z,
						Rotation = seg.Rotation
					});
					if (built != null && built.Parent == null)
					{
						built.Parent = building;
					}
				}
			}
		}
		finally
		{
			// набор рецепта живёт только в границах одного применения: застрявший набор
			// отвергал бы заявки следующей постройки
			ClearExpectedEmbedded();
		}
	}

	// Рефы путей, которые рецепт здания строит сам (непостроенные дети-пути, снятые до
	// DropUnbuiltEmbeddedTrackChildren). Вызывающий (применение интента) фиксирует набор
	// до удаления детей, а EnsureEmbeddedTracksBuilt на стороне применения строит только
	// его: заявки сверх набора не покрыты ценой постройки (игра включает в цену станции
	// только её собственные пути) и не строятся. Потоковая, как placement anchor:
	// применение идёт в границах одного вызова на главном потоке.
	[ThreadStatic]
	private static HashSet<string> _expectedEmbeddedKeys;

	// мировая позиция детей = позиция в рамке рецепта (до Place здание в 0,0,0) + якорь
	// установки — тот же сдвиг делает Building.Place для непостроенных детей
	internal static void SetExpectedEmbedded(Building recipeInstance)
	{
		ClearExpectedEmbedded();
		try
		{
			if (recipeInstance == null)
			{
				return;
			}
			// множество создаём и для рецепта без детей-путей (пустым): пока оно оставалось
			// null, белый список в EnsureEmbeddedTracksBuilt выключался целиком, и обычное
			// здание (склад, HQ, шахта — рецепта без путей) получало заявленные куски бесплатно
			_expectedEmbeddedKeys = new HashSet<string>();
			var anchor = _hasPlacementAnchor ? _placementAnchor : recipeInstance.Position;
			for (int i = 0; i < recipeInstance.ChildrenCount; i++)
			{
				if (recipeInstance.GetChild(i) is Track child && !child.IsBuilt)
				{
					_expectedEmbeddedKeys.Add(
						$"{child.AssetId}@{child.Position.X + anchor.X},{child.Position.Y + anchor.Y},{child.Position.Z + anchor.Z} "
							+ $"r{(int)child.Rotation}");
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"BuildingExtraSync.SetExpectedEmbedded failed: {ex.Message}");
			ClearExpectedEmbedded();
		}
	}

	internal static void ClearExpectedEmbedded()
	{
		_expectedEmbeddedKeys = null;
	}

	// Снимок набора рецепта для перепривязки уже стоящих путей: EnsureEmbeddedTracksBuilt
	// снимает набор по завершении, а перепривязке он нужен после него. null — набор не построен
	internal static HashSet<string> SnapshotExpectedEmbedded()
	{
		return _expectedEmbeddedKeys != null ? new HashSet<string>(_expectedEmbeddedKeys) : null;
	}

	/// <summary>Можно ли сделать уже стоящий кусок ребёнком нового здания. Ребёнок сносится
	/// каскадом вместе с родителем, поэтому кусок обязан стоять на позиции пути рецепта,
	/// быть путём той же компании (куски, построенные по заявке, получают компанию здания)
	/// и лежать у габарита здания. В «вместе» компания у всех одна: без набора рецепта
	/// ребёнком становился любой чужой рельс у площадки. Без фильтров заявка клиента
	/// делала ребёнком любую постройку без родителя — хоть чужую, хоть городскую
	/// дорогу — и снос каскадом уничтожал её</summary>
	internal static bool CanAdoptEmbedded(Building building, TrackSegmentDto embedded, Building standing,
		HashSet<string> recipeTracks)
	{
		return recipeTracks != null && recipeTracks.Contains(EmbeddedKey(embedded))
			&& standing is Track && standing.Company == building.Company
			&& RefNearFootprint(building, embedded.X, embedded.Z, 24);
	}

	private static string EmbeddedKey(TrackSegmentDto segment)
	{
		return $"{segment.AssetId}@{segment.X},{segment.Y},{segment.Z} r{segment.Rotation}";
	}
}
